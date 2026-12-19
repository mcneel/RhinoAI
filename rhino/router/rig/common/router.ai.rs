use std::collections::BTreeMap;
use std::fs::{self, File};
use std::io::{BufRead, BufReader, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, ExitStatus, Stdio};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread;
use std::time::{Duration, Instant};

use serde_json::{Value, json};

use super::error::{Context, RigError, RigResult};
use super::home::Home;
use super::process::{self, Signal};
use super::reply::{SlotView, ToolReply};
use super::target::LaunchTargets;
use super::{FAKE_EARLY_MS_ENV, FAKE_TAG_ENV, HOME_ENV};

pub const REPLY_TIMEOUT: Duration = Duration::from_secs(30);
pub const SPAWN_TIMEOUT: Duration = Duration::from_secs(45);
pub const DEFAULT_STARTUP_TIMEOUT_SECS: &str = "20";
pub const DEFAULT_TOOL_TIMEOUT_SECS: &str = "30";

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Debug)]
pub struct RequestId(i64);

impl RequestId {
    pub fn json(self) -> Value {
        Value::from(self.0)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Output {
    Read,
    Closed,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct Exit {
    pub status: ExitStatus,
    pub elapsed: Duration,
}

#[derive(Default)]
struct Seen {
    responses: BTreeMap<String, Value>,
    problems: Vec<String>,
    closed: bool,
}

#[derive(Default)]
struct Stdout {
    seen: Mutex<Seen>,
    changed: Condvar,
}

impl Stdout {
    fn lock(&self) -> MutexGuard<'_, Seen> {
        self.seen.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn accept(&self, raw: &[u8]) {
        let mut seen = self.lock();
        match parse_response(raw) {
            Ok((id, response)) if seen.responses.contains_key(&id) => seen.problems.push(format!("a second response for id {id}: {response}")),
            Ok((id, response)) => {
                seen.responses.insert(id, response);
            }
            Err(problem) => seen.problems.push(problem),
        }
        drop(seen);
        self.changed.notify_all();
    }

    fn close(&self) {
        self.lock().closed = true;
        self.changed.notify_all();
    }
}

fn parse_response(raw: &[u8]) -> Result<(String, Value), String> {
    let text = String::from_utf8_lossy(raw);
    let Some(line) = text.strip_suffix('\n') else {
        return Err(format!("stdout ended inside a line: {text}"));
    };
    if line.trim().is_empty() {
        return Err("a blank line on stdout".to_owned());
    }
    let message: Value = serde_json::from_str(line).map_err(|error| format!("a non-JSON line on stdout ({error}): {line}"))?;
    if message.get("jsonrpc").and_then(Value::as_str) != Some("2.0") {
        return Err(format!("a non-JSON-RPC line on stdout: {line}"));
    }
    let Some(id) = message.get("id").filter(|id| !id.is_null()) else {
        return Err(format!("a message without an id on stdout: {line}"));
    };
    if message.get("result").is_some() == message.get("error").is_some() {
        return Err(format!("a response without exactly one of result and error: {line}"));
    }
    Ok((id.to_string(), message))
}

fn read_stdout(stdout: ChildStdout, shared: &Stdout) {
    let mut reader = BufReader::new(stdout);
    let mut line = Vec::new();
    loop {
        line.clear();
        match reader.read_until(b'\n', &mut line) {
            Ok(0) | Err(_) => break,
            Ok(_) => shared.accept(&line),
        }
    }
    shared.close();
}

pub struct RouterProcess {
    child: Child,
    stdin: Option<ChildStdin>,
    stdout: Arc<Stdout>,
    next_id: i64,
    tag: String,
    stderr_log: PathBuf,
}

impl RouterProcess {
    pub fn start(exe: &Path, home: &Home, targets: &LaunchTargets, tag: &str, args: &[&str], env: &[(&str, &str)], output: Output) -> RigResult<RouterProcess> {
        let stderr_log = home.log(&format!("router-{tag}.stderr"));
        let stderr = File::create(&stderr_log).context(format!("create {}", stderr_log.display()))?;
        let mut command = process::isolated_command(exe);
        if let Some(early) = std::env::var_os(FAKE_EARLY_MS_ENV) {
            command.env(FAKE_EARLY_MS_ENV, early);
        }
        command.env(HOME_ENV, home.root()).env("HOME", home.user_home()).env("RHINO_MCP_LOG", "debug").env(FAKE_TAG_ENV, tag);
        for (version, target) in targets.overrides() {
            command.arg("--rhino-exe").arg(format!("{version}={}", target.display()));
        }
        command.args(["--startup-timeout", DEFAULT_STARTUP_TIMEOUT_SECS, "--tool-timeout", DEFAULT_TOOL_TIMEOUT_SECS]).args(args);
        command.envs(env.iter().copied());
        command.stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(stderr);
        let mut child = command.spawn().context(format!("start {}", exe.display()))?;
        let stdin = child.stdin.take();
        let stdout = Arc::new(Stdout::default());
        let piped = child.stdout.take().context("router stdout")?;
        match output {
            Output::Read => {
                let shared = Arc::clone(&stdout);
                thread::Builder::new().name(format!("stdout-{tag}")).spawn(move || read_stdout(piped, &shared)).context("start the stdout reader")?;
            }
            Output::Closed => {
                drop(piped);
                stdout.close();
            }
        }
        Ok(RouterProcess { child, stdin, stdout, next_id: 1, tag: tag.to_owned(), stderr_log })
    }

    pub fn pid(&self) -> u32 {
        self.child.id()
    }

    pub fn tag(&self) -> &str {
        &self.tag
    }

    pub fn send(&mut self, method: &str, params: Value) -> RigResult<RequestId> {
        let id = RequestId(self.next_id);
        self.next_id += 1;
        self.write_message(&json!({"jsonrpc": "2.0", "id": id.0, "method": method, "params": params}))?;
        Ok(id)
    }

    pub fn notify(&mut self, method: &str, params: Value) -> RigResult<()> {
        self.write_message(&json!({"jsonrpc": "2.0", "method": method, "params": params}))
    }

    pub fn send_raw(&mut self, bytes: &[u8]) -> RigResult<()> {
        let stdin = self.stdin.as_mut().context("router stdin is closed")?;
        stdin.write_all(bytes).and_then(|()| stdin.flush()).context("write to router stdin")
    }

    fn write_message(&mut self, message: &Value) -> RigResult<()> {
        let mut line = serde_json::to_vec(message)?;
        line.push(b'\n');
        self.send_raw(&line)
    }

    pub fn has_response(&self, id: RequestId) -> bool {
        self.stdout.lock().responses.contains_key(&id.0.to_string())
    }

    pub fn answered_ids(&self) -> Vec<String> {
        self.stdout.lock().responses.keys().cloned().collect()
    }

    pub fn stderr_log(&self) -> &Path {
        &self.stderr_log
    }

    pub fn response(&self, id: RequestId, timeout: Duration) -> RigResult<Value> {
        let key = id.0.to_string();
        let deadline = Instant::now() + timeout;
        let mut seen = self.stdout.lock();
        loop {
            if let Some(response) = seen.responses.get(&key) {
                return Ok(response.clone());
            }
            if seen.closed {
                return Err(RigError::new(format!("router stdout closed before the reply to request {key}{}", self.stderr_tail())));
            }
            let left = deadline.saturating_duration_since(Instant::now());
            if left.is_zero() {
                return Err(RigError::new(format!("no reply to request {key} within {timeout:?}{}", self.stderr_tail())));
            }
            seen = self.stdout.changed.wait_timeout(seen, left).map_or_else(|poisoned| poisoned.into_inner().0, |(guard, _)| guard);
        }
    }

    pub fn request(&mut self, method: &str, params: Value) -> RigResult<Value> {
        let id = self.send(method, params)?;
        self.response(id, REPLY_TIMEOUT)
    }

    pub fn result(&mut self, method: &str, params: Value) -> RigResult<Value> {
        let response = self.request(method, params)?;
        response.get("result").cloned().context(format!("{method} returned no result: {response}"))
    }

    pub fn initialize(&mut self) -> RigResult<Value> {
        self.result("initialize", json!({"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "rig", "version": "1"}}))
    }

    pub fn send_tool(&mut self, name: &str, arguments: Value) -> RigResult<RequestId> {
        self.send("tools/call", json!({"name": name, "arguments": arguments}))
    }

    pub fn tool_reply(&self, id: RequestId, timeout: Duration) -> RigResult<ToolReply> {
        ToolReply::from_response(&self.response(id, timeout)?)
    }

    pub fn call_tool_within(&mut self, name: &str, arguments: Value, timeout: Duration) -> RigResult<ToolReply> {
        let id = self.send_tool(name, arguments)?;
        self.tool_reply(id, timeout)
    }

    pub fn call_tool(&mut self, name: &str, arguments: Value) -> RigResult<ToolReply> {
        self.call_tool_within(name, arguments, REPLY_TIMEOUT)
    }

    pub fn list_slots(&mut self) -> RigResult<Vec<SlotView>> {
        self.call_tool("list_slots", json!({}))?.slots()
    }

    pub fn spawn_slot(&mut self, version: Value) -> RigResult<ToolReply> {
        self.call_tool_within("spawn_slot", json!({"version": version}), SPAWN_TIMEOUT)
    }

    pub fn close_slot(&mut self, slot: &str) -> RigResult<ToolReply> {
        self.call_tool_within("close_slot", json!({"slot": slot}), SPAWN_TIMEOUT)
    }

    pub fn close_stdin(&mut self) {
        self.stdin = None;
    }

    pub fn wait_exit(&mut self, timeout: Duration) -> RigResult<Option<ExitStatus>> {
        let deadline = Instant::now() + timeout;
        loop {
            if let Some(status) = self.child.try_wait().context("wait for the router")? {
                return Ok(Some(status));
            }
            if Instant::now() >= deadline {
                return Ok(None);
            }
            thread::sleep(Duration::from_millis(10));
        }
    }

    #[cfg(unix)]
    pub fn signal(&self, signal: Signal) -> RigResult<()> {
        process::signal(self.pid(), signal)
    }

    pub fn kill(&mut self) -> RigResult<()> {
        self.child.kill().context("kill the router")?;
        self.child.wait().context("reap the router")?;
        Ok(())
    }

    pub fn problems(&self) -> Vec<String> {
        self.stdout.lock().problems.clone()
    }

    pub fn finish(mut self, budget: Duration) -> RigResult<Exit> {
        let began = Instant::now();
        self.close_stdin();
        self.await_exit(began, budget)
    }

    #[cfg(unix)]
    pub fn stop_with(mut self, signal: Signal, budget: Duration) -> RigResult<Exit> {
        let began = Instant::now();
        self.signal(signal)?;
        self.await_exit(began, budget)
    }

    fn await_exit(&mut self, began: Instant, budget: Duration) -> RigResult<Exit> {
        let Some(status) = self.wait_exit(budget)? else {
            self.kill()?;
            return Err(RigError::new(format!("router {} did not exit within {budget:?}{}", self.pid(), self.stderr_tail())));
        };
        let elapsed = began.elapsed();
        self.drained(Duration::from_secs(2));
        let problems = self.problems();
        if problems.is_empty() {
            Ok(Exit { status, elapsed })
        } else {
            Err(RigError::new(format!("router stdout broke the protocol: {}", problems.join("; "))))
        }
    }

    fn drained(&self, timeout: Duration) {
        let deadline = Instant::now() + timeout;
        let mut seen = self.stdout.lock();
        while !seen.closed {
            let left = deadline.saturating_duration_since(Instant::now());
            if left.is_zero() {
                return;
            }
            seen = self.stdout.changed.wait_timeout(seen, left).map_or_else(|poisoned| poisoned.into_inner().0, |(guard, _)| guard);
        }
    }

    pub fn stderr_tail(&self) -> String {
        let text = fs::read(&self.stderr_log).map(|bytes| String::from_utf8_lossy(&bytes).into_owned()).unwrap_or_default();
        let lines: Vec<&str> = text.lines().collect();
        let tail = lines.get(lines.len().saturating_sub(15)..).unwrap_or_default();
        format!("\nrouter {} stderr ({}):\n{}", self.pid(), self.stderr_log.display(), tail.join("\n"))
    }
}

impl Drop for RouterProcess {
    fn drop(&mut self) {
        if matches!(self.child.try_wait(), Ok(None)) {
            let _ = self.child.kill();
            let _ = self.child.wait();
        }
    }
}
