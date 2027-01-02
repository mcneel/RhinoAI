use std::io::{self, BufRead};
use std::sync::Arc;
use std::thread;

use serde_json::{Map, Value};

use crate::app::dispatch::Dispatcher;
use crate::cancel::{Shutdown, ShutdownCause};
use crate::domain::text::{ID_CHARS, excerpt};
use crate::domain::tool::Tool;
use crate::mcp::calls::Calls;
use crate::mcp::catalog::Catalog;
use crate::mcp::exit_guard::ShutdownOnExit;
use crate::mcp::jsonrpc::{self, Incoming, RequestId, RpcCode};
use crate::mcp::writer::Writer;
use crate::{SERVER_NAME, VERSION};

pub const SUPPORTED_PROTOCOL_VERSIONS: [&str; 4] = ["2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"];
pub const LATEST_PROTOCOL_VERSION: &str = "2025-11-25";

const MAX_LINE_BYTES: usize = 64 * 1024 * 1024;
const KEPT_LINE_CAPACITY: usize = 64 * 1024;

#[derive(Debug)]
pub struct ServerParts {
    pub catalog: Catalog,
    pub dispatcher: Arc<Dispatcher>,
    pub writer: Writer,
    pub shutdown: Shutdown,
}

pub struct Server {
    catalog: Catalog,
    calls: Calls,
    writer: Writer,
    shutdown: Shutdown,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum LineRead {
    Line,
    TooLong,
    End,
}

impl Server {
    pub fn new(parts: ServerParts) -> Server {
        let ServerParts { catalog, dispatcher, writer, shutdown } = parts;
        let calls = Calls::new(dispatcher, writer.clone(), shutdown.clone());
        Server { catalog, calls, writer, shutdown }
    }

    pub fn start(self) -> io::Result<()> {
        let ends_session = ShutdownOnExit::new(self.shutdown.clone(), ShutdownCause::InputClosed);
        thread::Builder::new().name("stdin".to_owned()).spawn(move || {
            let _ends_session = ends_session;
            self.serve(&mut io::stdin().lock());
        })?;
        Ok(())
    }

    fn serve(&self, input: &mut impl BufRead) {
        let mut line = Vec::new();
        loop {
            match read_line(input, &mut line) {
                Ok(LineRead::Line) => self.handle(&line),
                Ok(LineRead::TooLong) => log_warn!("dropped a message longer than {MAX_LINE_BYTES} bytes"),
                Ok(LineRead::End) => return,
                Err(error) => {
                    log_error!("cannot read stdin: {error}");
                    return;
                }
            }
            line.clear();
            line.shrink_to(KEPT_LINE_CAPACITY);
        }
    }

    fn handle(&self, line: &[u8]) {
        match jsonrpc::parse_line(line) {
            Ok(None) => {}
            Ok(Some(Incoming::Request { id, method, params })) => self.request(id, &method, params),
            Ok(Some(Incoming::Notification { method, params })) => self.notification(&method, params.as_ref()),
            Err(error) => log_warn!("dropped a malformed message: {error}"),
        }
    }

    fn request(&self, id: RequestId, method: &str, params: Option<Value>) {
        let reply = match method {
            "initialize" => match negotiate(params.as_ref()) {
                Some(result) => jsonrpc::result_line(&id, &result),
                None => {
                    log_warn!("refused initialize (request {id}): params.protocolVersion is missing or not a string");
                    jsonrpc::error_line(&id, RpcCode::Internal, "An error occurred.")
                }
            },
            "ping" | "logging/setLevel" => jsonrpc::result_line(&id, &Value::Object(Map::new())),
            "tools/list" => jsonrpc::result_line_json(&id, self.catalog.list_result(cursor(params.as_ref()))),
            "tools/call" => match tool_call(params) {
                Ok((tool, arguments)) => {
                    self.calls.submit(id, tool, arguments);
                    return;
                }
                Err(message) => jsonrpc::error_line(&id, RpcCode::InvalidParams, &message),
            },
            _ => jsonrpc::error_line(&id, RpcCode::MethodNotFound, &format!("Method '{}' is not available.", excerpt(method, ID_CHARS))),
        };
        self.writer.send(reply);
    }

    fn notification(&self, method: &str, params: Option<&Value>) {
        match method {
            "notifications/cancelled" => match params.and_then(|params| params.get("requestId")).and_then(RequestId::parse) {
                Some(id) => self.calls.cancel(&id),
                None => log_warn!("dropped notifications/cancelled without a string or number requestId"),
            },
            "notifications/initialized" => {}
            _ => log_debug!("ignored notification {}", excerpt(method, ID_CHARS)),
        }
    }
}

fn negotiate(params: Option<&Value>) -> Option<Value> {
    let requested = params?.get("protocolVersion")?.as_str()?;
    let version = SUPPORTED_PROTOCOL_VERSIONS.into_iter().find(|supported| *supported == requested).unwrap_or(LATEST_PROTOCOL_VERSION);
    let capabilities = object([("tools", object([]))]);
    let server = object([("name", Value::from(SERVER_NAME)), ("version", Value::from(VERSION))]);
    Some(object([("protocolVersion", Value::from(version)), ("capabilities", capabilities), ("serverInfo", server)]))
}

fn cursor(params: Option<&Value>) -> Option<&Value> {
    params?.get("cursor").filter(|cursor| !cursor.is_null())
}

fn tool_call(params: Option<Value>) -> Result<(Tool, Option<Value>), String> {
    let Some(Value::Object(mut params)) = params else {
        return Err("Missing tool name.".to_owned());
    };
    let tool = match params.get("name") {
        Some(Value::String(name)) => Tool::find(name).ok_or_else(|| format!("Unknown tool: '{}'", excerpt(name, ID_CHARS)))?,
        _ => return Err("Missing tool name.".to_owned()),
    };
    Ok((tool, params.remove("arguments")))
}

fn object<const N: usize>(members: [(&str, Value); N]) -> Value {
    Value::Object(members.into_iter().map(|(name, value)| (name.to_owned(), value)).collect())
}

fn read_line(input: &mut impl BufRead, line: &mut Vec<u8>) -> io::Result<LineRead> {
    line.clear();
    let mut too_long = false;
    loop {
        let available = match input.fill_buf() {
            Ok(available) => available,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            Err(error) => return Err(error),
        };
        if available.is_empty() {
            return Ok(match (too_long, line.is_empty()) {
                (true, _) => LineRead::TooLong,
                (false, true) => LineRead::End,
                (false, false) => LineRead::Line,
            });
        }
        let newline = available.iter().position(|byte| *byte == b'\n');
        let chunk = available.get(..newline.unwrap_or(available.len())).unwrap_or_default();
        if too_long || line.len().saturating_add(chunk.len()) > MAX_LINE_BYTES {
            too_long = true;
            line.clear();
        } else {
            line.extend_from_slice(chunk);
        }
        let used = newline.map_or(chunk.len(), |at| at.saturating_add(1));
        input.consume(used);
        if newline.is_some() {
            return Ok(if too_long { LineRead::TooLong } else { LineRead::Line });
        }
    }
}
