#[path = "reply.ai.rs"]
pub mod reply;
#[path = "transport.ai.rs"]
mod transport;

use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;

use serde_json::{Map, Value};

use crate::domain::ids::Port;
use crate::domain::plugin::{ContentBlock, ControlError, ControlTool, PluginCallError, PluginResult};
use crate::domain::tool::PluginTool;

pub const MAX_RESPONSE_BYTES: usize = 64 * 1024 * 1024;

#[derive(Clone, Debug)]
pub struct RhinoClient {
    transport: transport::Transport,
}

impl RhinoClient {
    pub fn new() -> RhinoClient {
        RhinoClient { transport: transport::Transport::new() }
    }

    pub fn call_tool(&self, port: Port, tool: PluginTool, arguments: Map<String, Value>, timeout: Duration) -> Result<PluginResult, PluginCallError> {
        self.call(port, tool.name(), arguments, timeout)
    }

    pub fn spawn_listener(&self, via: Port, timeout: Duration) -> Result<Port, ControlError> {
        let reply = self.control(via, ControlTool::SpawnListener, Map::new(), timeout)?;
        let port = reply_field(&reply, "port").and_then(|port| port.as_i64()).and_then(|raw| Port::from_i64(raw).ok());
        port.ok_or(ControlError::Unexpected { reply })
    }

    pub fn close_listener(&self, via: Port, target: Port, timeout: Duration) -> Result<bool, ControlError> {
        let mut arguments = Map::new();
        arguments.insert("port".to_owned(), Value::from(target.get()));
        let reply = self.control(via, ControlTool::CloseListener, arguments, timeout)?;
        let closed = reply_field(&reply, "closed").and_then(|closed| closed.as_bool());
        closed.ok_or(ControlError::Unexpected { reply })
    }

    pub fn quit_app(&self, port: Port, timeout: Duration) -> Result<(), ControlError> {
        let reply = self.control(port, ControlTool::QuitApp, Map::new(), timeout)?;
        match reply_field(&reply, "scheduled").and_then(|scheduled| scheduled.as_bool()) {
            Some(true) => Ok(()),
            _ => Err(ControlError::Unexpected { reply }),
        }
    }

    fn call(&self, port: Port, name: &str, arguments: Map<String, Value>, timeout: Duration) -> Result<PluginResult, PluginCallError> {
        let reply = self.transport.post(port, &request(name, arguments), timeout)?;
        reply::parse_reply(reply.status, reply.content_type.as_deref(), &reply.body)
    }

    fn control(&self, port: Port, tool: ControlTool, arguments: Map<String, Value>, timeout: Duration) -> Result<String, ControlError> {
        let result = self.call(port, tool.name(), arguments, timeout).map_err(ControlError::Call)?;
        let text = match result.first_text() {
            Some(text) => text.to_owned(),
            None => Value::Array(result.content.into_iter().map(ContentBlock::into_value).collect()).to_string(),
        };
        if result.is_error { Err(ControlError::Refused { message: text }) } else { Ok(text) }
    }
}

impl Default for RhinoClient {
    fn default() -> RhinoClient {
        RhinoClient::new()
    }
}

fn request(name: &str, arguments: Map<String, Value>) -> Vec<u8> {
    static NEXT_ID: AtomicU64 = AtomicU64::new(1);
    let mut params = Map::new();
    params.insert("name".to_owned(), Value::from(name));
    params.insert("arguments".to_owned(), Value::Object(arguments));
    let mut request = Map::new();
    request.insert("jsonrpc".to_owned(), Value::from("2.0"));
    request.insert("id".to_owned(), Value::from(NEXT_ID.fetch_add(1, Ordering::Relaxed)));
    request.insert("method".to_owned(), Value::from("tools/call"));
    request.insert("params".to_owned(), Value::Object(params));
    Value::Object(request).to_string().into_bytes()
}

fn reply_field(reply: &str, name: &str) -> Option<Value> {
    match serde_json::from_str::<Value>(reply) {
        Ok(Value::Object(mut object)) => object.remove(name),
        _ => None,
    }
}
