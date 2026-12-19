use std::net::TcpStream;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, OnceLock};
use std::thread;
use std::time::{Duration, Instant};

use rhino_mcp_router::domain::tool::SNAPSHOT_JSON;
use serde_json::{Value, json};

use crate::common::journal::Event;
use crate::http::{Request, Response};
use crate::listener::Family;
use crate::mode::CallMode;
use crate::rhino::Rhino;

const READ_TIMEOUT: Duration = Duration::from_secs(30);
const STOP_POLL: Duration = Duration::from_millis(10);
const IMAGE_DATA: &str = "aGVsbG8=";

enum Reply {
    Http(Response),
    RespondThenReplaceDocument(Response),
    RespondThenCloseDocument(Response),
    Drop,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Control {
    SpawnListener,
    CloseListener,
    QuitApp,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Tool {
    Control(Control),
    Plugin(&'static str),
}

impl Tool {
    fn find(name: &str) -> Option<Tool> {
        let controls =
            [("_router_spawn_listener", Control::SpawnListener), ("_router_close_listener", Control::CloseListener), ("_router_quit_app", Control::QuitApp)];
        if let Some((_, control)) = controls.iter().find(|(control, _)| control.eq_ignore_ascii_case(name)) {
            return Some(Tool::Control(*control));
        }
        snapshot().names.iter().find(|tool| tool.eq_ignore_ascii_case(name)).map(|tool| Tool::Plugin(tool.as_str()))
    }

    fn name(self) -> &'static str {
        match self {
            Tool::Control(Control::SpawnListener) => "_router_spawn_listener",
            Tool::Control(Control::CloseListener) => "_router_close_listener",
            Tool::Control(Control::QuitApp) => "_router_quit_app",
            Tool::Plugin(name) => name,
        }
    }
}

struct Snapshot {
    tools: Value,
    names: Vec<String>,
}

fn snapshot() -> &'static Snapshot {
    static SNAPSHOT: OnceLock<Snapshot> = OnceLock::new();
    SNAPSHOT.get_or_init(|| {
        let tools = serde_json::from_str::<Value>(SNAPSHOT_JSON).unwrap_or_else(|_| Value::Array(Vec::new()));
        let names = tools.as_array().map(|tools| tools.iter().filter_map(|tool| tool.get("name")?.as_str().map(str::to_owned)).collect()).unwrap_or_default();
        Snapshot { tools, names }
    })
}

pub fn serve(rhino: &Arc<Rhino>, port: u16, hold_calls: bool, stream: TcpStream, family: Family, stopped: &AtomicBool) {
    let _ = stream.set_read_timeout(Some(READ_TIMEOUT));
    let Ok(request) = Request::read(&stream) else {
        return;
    };
    match respond(rhino, port, hold_calls, &request, family, stopped) {
        Reply::Http(response) => {
            let _ = response.write_to(&stream);
        }
        Reply::RespondThenReplaceDocument(response) => {
            let _ = response.write_to(&stream);
            drop(stream);
            rhino.replace_document(port);
        }
        Reply::RespondThenCloseDocument(response) => {
            let _ = response.write_to(&stream);
            drop(stream);
            rhino.stop(port, true);
        }
        Reply::Drop => {}
    }
}

fn respond(rhino: &Arc<Rhino>, port: u16, hold_calls: bool, request: &Request, family: Family, stopped: &AtomicBool) -> Reply {
    if let Some(rejection) = host_rejection(request.header("host").unwrap_or_default(), family, port) {
        return Reply::Http(rejection);
    }
    if request.header("origin").is_some_and(|origin| !loopback_origin(origin)) {
        return Reply::Http(Response::empty(403));
    }
    if !request.path.trim_end_matches('/').is_empty() {
        return Reply::Http(Response::empty(404));
    }
    if request.method != "POST" {
        return Reply::Http(Response::empty(405));
    }
    let message = match serde_json::from_slice::<Value>(&request.body) {
        Ok(Value::Object(message)) => message,
        _ => return json(&error(Value::Null, -32700, "Parse error")),
    };
    let id = message.get("id").cloned().unwrap_or(Value::Null);
    let Some(method) = message.get("method").and_then(Value::as_str) else {
        return json(&error(id, -32600, "Invalid request"));
    };
    if id.is_null() {
        return Reply::Http(Response::empty(204));
    }
    match method {
        "initialize" => json(&result(
            id,
            json!({
                "protocolVersion": "2024-11-05",
                "capabilities": {"tools": {"listChanged": false}, "resources": {"subscribe": false, "listChanged": false}},
                "serverInfo": {"name": "rhino-mcp", "version": "0.4.0.0"},
            }),
        )),
        "ping" => json(&result(id, json!({}))),
        "tools/list" => json(&result(id, json!({"tools": snapshot().tools}))),
        "tools/call" => tools_call(rhino, port, hold_calls, id, message.get("params"), stopped),
        other => json(&error(id, -32601, &format!("Method '{other}' is not implemented by this server."))),
    }
}

#[cfg(not(windows))]
fn host_rejection(host: &str, family: Family, port: u16) -> Option<Response> {
    let expected = match family {
        Family::V4 => format!("127.0.0.1:{port}"),
        Family::V6 => format!("localhost:{port}"),
    };
    if host.eq_ignore_ascii_case(&expected) {
        None
    } else if family == Family::V6 && host == format!("[::1]:{port}") {
        Some(Response::new(400, Some("text/html"), "<h1>Bad Request (Invalid host)</h1>"))
    } else {
        Some(Response::new(404, Some("text/html"), "<h1>Not Found (Not Found)</h1>"))
    }
}

#[cfg(windows)]
fn host_rejection(host: &str, _family: Family, port: u16) -> Option<Response> {
    (!host.eq_ignore_ascii_case(&format!("localhost:{port}"))).then(|| Response::new(400, Some("text/html"), "<h1>Bad Request - Invalid Hostname</h1>"))
}

fn loopback_origin(origin: &str) -> bool {
    let rest = origin.split_once("://").map_or(origin, |(_, rest)| rest);
    let host = match rest.strip_prefix('[') {
        Some(bracketed) => bracketed.split(']').next(),
        None => rest.split([':', '/']).next(),
    };
    host.is_some_and(|host| ["localhost", "127.0.0.1", "::1"].iter().any(|loopback| host.eq_ignore_ascii_case(loopback)))
}

fn tools_call(rhino: &Arc<Rhino>, port: u16, hold_calls: bool, id: Value, params: Option<&Value>, stopped: &AtomicBool) -> Reply {
    let Some(name) = params.and_then(|params| params.get("name")).and_then(Value::as_str) else {
        return json(&error(id, -32602, "Missing tool name."));
    };
    let Some(tool) = Tool::find(name) else {
        return json(&error(id, -32601, &format!("Tool '{name}' is not registered.")));
    };
    let arguments = params.and_then(|params| params.get("arguments")).filter(|arguments| !arguments.is_null()).cloned().unwrap_or_else(|| json!({}));
    rhino.record(Event::Call { port, tool: tool.name().to_owned(), arguments: arguments.clone() });
    if hold_calls {
        while !stopped.load(Ordering::SeqCst) {
            thread::sleep(STOP_POLL);
        }
        return Reply::Http(Response::empty(200));
    }
    let reply = match tool {
        Tool::Control(control) => control_reply(rhino, id, control, &arguments),
        Tool::Plugin(tool) => plugin_reply(rhino, port, id, tool, &arguments, stopped),
    };
    match reply {
        Reply::Http(_) if stopped.load(Ordering::SeqCst) => Reply::Http(Response::empty(200)),
        reply => reply,
    }
}

fn control_reply(rhino: &Arc<Rhino>, id: Value, control: Control, arguments: &Value) -> Reply {
    match control {
        Control::SpawnListener => {
            if let Some(delay) = rhino.behavior().slow_spawn {
                thread::sleep(delay);
            }
            if rhino.behavior().refuse_spawn {
                return json(&result(id, failure("InvalidOperationException: No new RhinoDoc appeared.")));
            }
            match rhino.listen_on_next_port(false) {
                Ok(port) => json(&result(id, content(vec![text(json!({"port": port}).to_string())]))),
                Err(_) => json(&result(id, failure("InvalidOperationException: No free port available for new doc; could not start MCP listener."))),
            }
        }
        Control::CloseListener => {
            let port = arguments.get("port").and_then(Value::as_u64).and_then(|port| u16::try_from(port).ok());
            let closed = port.is_some_and(|port| rhino.stop(port, false));
            json(&result(id, content(vec![text(json!({"closed": closed}).to_string())])))
        }
        Control::QuitApp => {
            rhino.schedule_quit();
            json(&result(id, content(vec![text(json!({"scheduled": true}).to_string())])))
        }
    }
}

fn plugin_reply(rhino: &Arc<Rhino>, port: u16, id: Value, tool: &str, arguments: &Value, stopped: &AtomicBool) -> Reply {
    let per_call = (tool == "run_python").then(|| arguments.get("script").and_then(Value::as_str).and_then(CallMode::parse)).flatten();
    let echo = || text(json!({"tool": tool, "arguments": arguments, "pid": rhino.pid(), "port": port}).to_string());
    match per_call.unwrap_or(rhino.behavior().call) {
        CallMode::Normal if tool == "get_viewport_image" => json(&result(id, content(vec![echo(), image()]))),
        CallMode::Normal => json(&result(id, content(vec![echo()]))),
        CallMode::Sleep(duration) => {
            if sleep_unless_stopped(stopped, duration) {
                Reply::Http(Response::empty(200))
            } else {
                json(&result(id, content(vec![echo()])))
            }
        }
        CallMode::Drop => Reply::Drop,
        CallMode::Gone => {
            rhino.stop(port, true);
            Reply::Drop
        }
        CallMode::Unbind => {
            rhino.stop(port, false);
            Reply::Drop
        }
        CallMode::Crash => rhino.crash(),
        CallMode::IsError => {
            let advice = text(json!({"error": "Bad argument", "message": "nope", "guidance": "fix it"}).to_string());
            json(&result(id, json!({"content": [advice, echo()], "isError": true})))
        }
        CallMode::ImageFirst => json(&result(id, content(vec![image(), echo()]))),
        CallMode::Empty => json(&result(id, content(Vec::new()))),
        CallMode::Multi => {
            json(&result(id, json!({"content": [text(json!({"message": "two blocks"}).to_string()), echo()], "structuredContent": {"answer": 42}})))
        }
        CallMode::Html => Reply::Http(Response::new(200, Some("text/html; charset=utf-8"), "<html><body>not json</body></html>")),
        CallMode::Sse => Reply::Http(Response::new(200, Some("text/event-stream"), format!("event: message\ndata: {}\n\n", result(id, content(vec![echo()]))))),
        CallMode::SseNoData => Reply::Http(Response::new(200, Some("text/event-stream"), "event: message\n\n")),
        CallMode::Status(code) => Reply::Http(Response::new(code, Some("text/plain"), format!("fake status {code}"))),
        CallMode::RpcError => json(&error(id, -32000, "fake failure")),
        CallMode::NoResult => json(&json!({"jsonrpc": "2.0", "id": id})),
        CallMode::EmptyBody => Reply::Http(Response::empty(200)),
        CallMode::ReplaceDoc => Reply::RespondThenReplaceDocument(Response::json(&result(id, content(vec![echo()])))),
        CallMode::CloseDoc => Reply::RespondThenCloseDocument(Response::json(&result(id, content(vec![echo()])))),
    }
}

fn sleep_unless_stopped(stopped: &AtomicBool, duration: Duration) -> bool {
    let deadline = Instant::now() + duration;
    while Instant::now() < deadline {
        if stopped.load(Ordering::SeqCst) {
            return true;
        }
        thread::sleep(STOP_POLL.min(deadline.saturating_duration_since(Instant::now())));
    }
    stopped.load(Ordering::SeqCst)
}

fn json(message: &Value) -> Reply {
    Reply::Http(Response::json(message))
}

fn result(id: Value, result: Value) -> Value {
    json!({"jsonrpc": "2.0", "id": id, "result": result})
}

fn error(id: Value, code: i64, message: &str) -> Value {
    json!({"jsonrpc": "2.0", "id": id, "error": {"code": code, "message": message}})
}

fn text(text: String) -> Value {
    json!({"type": "text", "text": text})
}

fn image() -> Value {
    json!({"type": "image", "data": IMAGE_DATA, "mimeType": "image/jpeg"})
}

fn content(blocks: Vec<Value>) -> Value {
    json!({"content": blocks})
}

fn failure(message: &str) -> Value {
    json!({"content": [text(message.to_owned())], "isError": true})
}
