use std::fmt;
use std::time::Duration;

use serde_json::{Map, Value};

use super::text::{BODY_CHARS, DETAIL_CHARS, JsonKind, excerpt};

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct ContentBlock(Map<String, Value>);

impl ContentBlock {
    pub fn parse(value: Value) -> Result<ContentBlock, MalformedResult> {
        match value {
            Value::Object(block) if block.get("type").is_some_and(Value::is_string) => Ok(ContentBlock(block)),
            Value::Object(_) => Err(MalformedResult("a content block has no string \"type\"".to_owned())),
            other => Err(MalformedResult(format!("a content block is {}, not an object", JsonKind::of(&other)))),
        }
    }

    pub fn text(text: impl Into<String>) -> ContentBlock {
        let mut block = Map::new();
        block.insert("type".to_owned(), Value::from("text"));
        block.insert("text".to_owned(), Value::String(text.into()));
        ContentBlock(block)
    }

    pub fn kind(&self) -> &str {
        self.0.get("type").and_then(Value::as_str).unwrap_or_default()
    }

    pub fn is_text(&self) -> bool {
        self.kind() == "text"
    }

    pub fn text_value(&self) -> Option<&Value> {
        if self.is_text() { self.0.get("text") } else { None }
    }

    pub fn into_value(self) -> Value {
        Value::Object(self.0)
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct MalformedResult(pub String);

impl fmt::Display for MalformedResult {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct PluginResult {
    pub content: Vec<ContentBlock>,
    pub is_error: bool,
    pub structured_content: Option<Value>,
}

impl PluginResult {
    pub fn from_result(result: Value) -> Result<PluginResult, MalformedResult> {
        let Value::Object(mut result) = result else {
            return Err(MalformedResult(format!("\"result\" is {}, not an object", JsonKind::of(&result))));
        };
        let content = match result.remove("content") {
            None | Some(Value::Null) => Vec::new(),
            Some(Value::Array(blocks)) => blocks.into_iter().map(ContentBlock::parse).collect::<Result<_, _>>()?,
            Some(other) => return Err(MalformedResult(format!("\"content\" is {}, not an array", JsonKind::of(&other)))),
        };
        let is_error = match result.remove("isError") {
            None | Some(Value::Null) => false,
            Some(Value::Bool(flag)) => flag,
            Some(other) => return Err(MalformedResult(format!("\"isError\" is {}, not a boolean", JsonKind::of(&other)))),
        };
        let structured_content = result.remove("structuredContent").filter(|value| !value.is_null());
        Ok(PluginResult { content, is_error, structured_content })
    }

    pub fn first_text(&self) -> Option<&str> {
        self.content.first().and_then(ContentBlock::text_value).and_then(Value::as_str)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum ControlTool {
    SpawnListener,
    CloseListener,
    QuitApp,
}

impl ControlTool {
    pub fn name(self) -> &'static str {
        match self {
            ControlTool::SpawnListener => "_router_spawn_listener",
            ControlTool::CloseListener => "_router_close_listener",
            ControlTool::QuitApp => "_router_quit_app",
        }
    }
}

impl fmt::Display for ControlTool {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.name())
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum ReplyProblem {
    Empty,
    NotJson { detail: String, body: String },
    SseWithoutData { body: String },
    RpcError { error: String },
    NoResult { body: String },
    Malformed { detail: String, body: String },
}

impl fmt::Display for ReplyProblem {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ReplyProblem::Empty => f.write_str("the reply body was empty"),
            ReplyProblem::NotJson { detail, body } => write!(f, "the reply is not JSON ({}): {}", excerpt(detail, DETAIL_CHARS), excerpt(body, BODY_CHARS)),
            ReplyProblem::SseWithoutData { body } => write!(f, "no `data:` line in the SSE reply: {}", excerpt(body, BODY_CHARS)),
            ReplyProblem::RpcError { error } => write!(f, "MCP error: {}", excerpt(error, BODY_CHARS)),
            ReplyProblem::NoResult { body } => write!(f, "the reply has neither result nor error: {}", excerpt(body, BODY_CHARS)),
            ReplyProblem::Malformed { detail, body } => write!(f, "malformed result ({}): {}", excerpt(detail, DETAIL_CHARS), excerpt(body, BODY_CHARS)),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum PluginCallError {
    Connection { detail: String },
    Timeout { after: Duration },
    Status { status: u16, body: String },
    TooLarge { limit: usize },
    Reply(ReplyProblem),
}

impl fmt::Display for PluginCallError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            PluginCallError::Connection { detail } => write!(f, "connection failed: {}", excerpt(detail, DETAIL_CHARS)),
            PluginCallError::Timeout { after } => write!(f, "no reply within {}s", after.as_secs()),
            PluginCallError::Status { status, body } => write!(f, "HTTP {status}: {}", excerpt(body, BODY_CHARS)),
            PluginCallError::TooLarge { limit } => write!(f, "the reply is larger than {limit} bytes"),
            PluginCallError::Reply(problem) => problem.fmt(f),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum ControlError {
    Call(PluginCallError),
    Refused { message: String },
    Unexpected { reply: String },
}

impl fmt::Display for ControlError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ControlError::Call(error) => error.fmt(f),
            ControlError::Refused { message } => write!(f, "the plugin refused: {}", excerpt(message, DETAIL_CHARS)),
            ControlError::Unexpected { reply } => write!(f, "unexpected payload: {}", excerpt(reply, BODY_CHARS)),
        }
    }
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::PluginResult;

    #[test]
    fn results_keep_every_block_and_flag() {
        let result = PluginResult::from_result(json!({
            "content": [{"type":"text","text":"{}"}, {"type":"image","data":"aGk=","mimeType":"image/jpeg"}],
            "isError": true,
            "structuredContent": {"a": 1}
        }))
        .unwrap();
        assert_eq!(result.content.len(), 2);
        assert!(result.is_error);
        assert_eq!(result.first_text(), Some("{}"));
        assert_eq!(result.structured_content, Some(json!({"a": 1})));
    }

    #[test]
    fn missing_content_is_empty_and_wrong_shapes_are_malformed() {
        assert_eq!(PluginResult::from_result(json!({})).unwrap().content.len(), 0);
        assert!(PluginResult::from_result(json!({"content": "text"})).is_err());
        assert!(PluginResult::from_result(json!({"content": [1]})).is_err());
        assert!(PluginResult::from_result(json!({"content": [{"text": "x"}]})).is_err());
        assert!(PluginResult::from_result(json!({"isError": "yes"})).is_err());
        assert!(PluginResult::from_result(json!([])).is_err());
    }
}
