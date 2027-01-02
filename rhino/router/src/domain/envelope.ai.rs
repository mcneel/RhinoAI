use std::fmt;
use std::path::PathBuf;

use serde_json::{Map, Value};

use super::ids::SlotId;
use super::plugin::{ContentBlock, PluginResult};
use super::slot::Slot;
use super::tool::PluginTool;
use super::version::SlotVersion;

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum ErrorCode {
    SlotNotFound,
    CannotCloseAdopted,
    CannotCloseOtherSession,
    CloseFailed,
    WrongRhinoVersion,
    RhinoNotInstalled,
    RhinoAlreadyRunning,
    StartupTimeout,
    SpawnFailed,
    Cancelled,
    ExistingRhinoUnreachable,
    RhinoClosed,
    ListenerGone,
    RhinoCrashed,
    PluginHttpError,
    ToolCallFailed,
    ToolTimeout,
    ResponseTooLarge,
    InvalidArgument,
    StateError,
    RouterBusy,
    Unexpected,
}

impl ErrorCode {
    pub const ALL: [ErrorCode; 22] = [
        ErrorCode::SlotNotFound,
        ErrorCode::CannotCloseAdopted,
        ErrorCode::CannotCloseOtherSession,
        ErrorCode::CloseFailed,
        ErrorCode::WrongRhinoVersion,
        ErrorCode::RhinoNotInstalled,
        ErrorCode::RhinoAlreadyRunning,
        ErrorCode::StartupTimeout,
        ErrorCode::SpawnFailed,
        ErrorCode::Cancelled,
        ErrorCode::ExistingRhinoUnreachable,
        ErrorCode::RhinoClosed,
        ErrorCode::ListenerGone,
        ErrorCode::RhinoCrashed,
        ErrorCode::PluginHttpError,
        ErrorCode::ToolCallFailed,
        ErrorCode::ToolTimeout,
        ErrorCode::ResponseTooLarge,
        ErrorCode::InvalidArgument,
        ErrorCode::StateError,
        ErrorCode::RouterBusy,
        ErrorCode::Unexpected,
    ];

    pub fn as_str(self) -> &'static str {
        match self {
            ErrorCode::SlotNotFound => "slot_not_found",
            ErrorCode::CannotCloseAdopted => "cannot_close_adopted",
            ErrorCode::CannotCloseOtherSession => "cannot_close_other_session",
            ErrorCode::CloseFailed => "close_failed",
            ErrorCode::WrongRhinoVersion => "wrong_rhino_version",
            ErrorCode::RhinoNotInstalled => "rhino_not_installed",
            ErrorCode::RhinoAlreadyRunning => "rhino_already_running",
            ErrorCode::StartupTimeout => "startup_timeout",
            ErrorCode::SpawnFailed => "spawn_failed",
            ErrorCode::Cancelled => "cancelled",
            ErrorCode::ExistingRhinoUnreachable => "existing_rhino_unreachable",
            ErrorCode::RhinoClosed => "rhino_closed",
            ErrorCode::ListenerGone => "listener_gone",
            ErrorCode::RhinoCrashed => "rhino_crashed",
            ErrorCode::PluginHttpError => "plugin_http_error",
            ErrorCode::ToolCallFailed => "tool_call_failed",
            ErrorCode::ToolTimeout => "tool_timeout",
            ErrorCode::ResponseTooLarge => "response_too_large",
            ErrorCode::InvalidArgument => "invalid_argument",
            ErrorCode::StateError => "state_error",
            ErrorCode::RouterBusy => "router_busy",
            ErrorCode::Unexpected => "unexpected",
        }
    }
}

impl fmt::Display for ErrorCode {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct ToolError {
    pub code: ErrorCode,
    pub message: String,
    pub crash_report: Option<PathBuf>,
}

impl ToolError {
    pub fn new(code: ErrorCode, message: impl fmt::Display) -> ToolError {
        ToolError { code, message: message.to_string(), crash_report: None }
    }

    pub fn unexpected(detail: impl fmt::Display) -> ToolError {
        ToolError::new(ErrorCode::Unexpected, format_args!("The router hit an internal error: {detail}"))
    }

    pub fn to_json(&self) -> Value {
        let mut error = Map::new();
        error.insert("code".to_owned(), Value::from(self.code.as_str()));
        error.insert("message".to_owned(), Value::from(self.message.as_str()));
        if let Some(path) = &self.crash_report {
            error.insert("crashReportPath".to_owned(), Value::from(path.to_string_lossy().into_owned()));
        }
        Value::Object(error)
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct AutoSpawned {
    pub slot: SlotId,
    pub version: SlotVersion,
    pub tool: PluginTool,
}

impl AutoSpawned {
    pub fn new(slot: &Slot, tool: PluginTool) -> AutoSpawned {
        AutoSpawned { slot: slot.id.clone(), version: slot.version.clone(), tool }
    }

    pub fn reason(&self) -> String {
        format!("Auto-spawned Rhino {} to serve '{}' (no `slot` argument was passed and no matching Rhino was already running).", self.version, self.tool)
    }

    pub fn to_json(&self) -> Value {
        let mut notice = Map::new();
        notice.insert("slotId".to_owned(), Value::from(self.slot.as_str()));
        notice.insert("version".to_owned(), Value::from(self.version.as_str()));
        notice.insert("reason".to_owned(), Value::from(self.reason()));
        Value::Object(notice)
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Payload(Value);

impl Payload {
    pub fn new(value: Value) -> Option<Payload> {
        (!value.is_null()).then_some(Payload(value))
    }

    pub fn slot(slot: &Slot) -> Payload {
        Payload(slot.to_json())
    }

    pub fn slots(slots: &[Slot]) -> Payload {
        Payload(Value::Array(slots.iter().map(Slot::to_json).collect()))
    }

    pub fn closed() -> Payload {
        let mut closed = Map::new();
        closed.insert("closed".to_owned(), Value::Bool(true));
        Payload(Value::Object(closed))
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum Outcome {
    Payload(Payload),
    Empty,
    Error(ToolError),
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct ReturnResult {
    pub outcome: Outcome,
    pub auto_spawned: Option<AutoSpawned>,
}

impl ReturnResult {
    pub fn payload(payload: Payload) -> ReturnResult {
        ReturnResult { outcome: Outcome::Payload(payload), auto_spawned: None }
    }

    pub fn error(error: ToolError) -> ReturnResult {
        ReturnResult { outcome: Outcome::Error(error), auto_spawned: None }
    }

    pub fn with_auto_spawned(self, auto_spawned: Option<AutoSpawned>) -> ReturnResult {
        ReturnResult { auto_spawned, ..self }
    }

    pub fn is_error(&self) -> bool {
        matches!(self.outcome, Outcome::Error(_))
    }

    pub fn into_json(self) -> Value {
        let mut envelope = Map::new();
        match self.outcome {
            Outcome::Payload(payload) => {
                envelope.insert("payload".to_owned(), payload.0);
            }
            Outcome::Empty => {}
            Outcome::Error(error) => {
                envelope.insert("error".to_owned(), error.to_json());
            }
        }
        if let Some(auto_spawned) = &self.auto_spawned {
            envelope.insert("autoSpawnedSlot".to_owned(), auto_spawned.to_json());
        }
        Value::Object(envelope)
    }

    pub fn into_text(self) -> String {
        self.into_json().to_string()
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct PluginSplit {
    pub outcome: Outcome,
    pub rest: Vec<ContentBlock>,
    pub is_error: bool,
    pub structured_content: Option<Value>,
}

impl PluginSplit {
    pub fn from_result(result: PluginResult) -> PluginSplit {
        let PluginResult { content, is_error, structured_content } = result;
        let mut blocks = content.into_iter();
        let (outcome, rest) = match blocks.next() {
            None => (Outcome::Empty, Vec::new()),
            Some(first) if first.is_text() => (first_text_outcome(first.text_value()), blocks.collect()),
            Some(first) => (Outcome::Empty, std::iter::once(first).chain(blocks).collect()),
        };
        PluginSplit { outcome, rest, is_error, structured_content }
    }
}

fn first_text_outcome(text: Option<&Value>) -> Outcome {
    let payload = match text {
        None | Some(Value::Null) => None,
        Some(Value::String(text)) => match serde_json::from_str::<Value>(text) {
            Ok(parsed) => Payload::new(parsed),
            Err(_) => Payload::new(Value::String(text.clone())),
        },
        Some(other) => Payload::new(other.clone()),
    };
    payload.map_or(Outcome::Empty, Outcome::Payload)
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct ToolResult {
    pub content: Vec<ContentBlock>,
    pub is_error: bool,
    pub structured_content: Option<Value>,
}

impl ToolResult {
    pub fn envelope(result: ReturnResult) -> ToolResult {
        let is_error = result.is_error();
        ToolResult { content: vec![ContentBlock::text(result.into_text())], is_error, structured_content: None }
    }

    pub fn proxied(result: ReturnResult, rest: Vec<ContentBlock>, plugin_is_error: bool, structured_content: Option<Value>) -> ToolResult {
        let is_error = plugin_is_error || result.is_error();
        let mut content = Vec::with_capacity(rest.len() + 1);
        content.push(ContentBlock::text(result.into_text()));
        content.extend(rest);
        ToolResult { content, is_error, structured_content }
    }

    pub fn into_json(self) -> Value {
        let mut result = Map::new();
        result.insert("content".to_owned(), Value::Array(self.content.into_iter().map(ContentBlock::into_value).collect()));
        if self.is_error {
            result.insert("isError".to_owned(), Value::Bool(true));
        }
        if let Some(structured) = self.structured_content {
            result.insert("structuredContent".to_owned(), structured);
        }
        Value::Object(result)
    }
}

#[cfg(test)]
mod tests {
    use serde_json::{Value, json};

    use super::{ErrorCode, Outcome, Payload, PluginSplit, ReturnResult, ToolError, ToolResult};
    use crate::domain::plugin::PluginResult;

    fn split(result: Value) -> PluginSplit {
        PluginSplit::from_result(PluginResult::from_result(result).unwrap())
    }

    const EMPTY: ReturnResult = ReturnResult { outcome: Outcome::Empty, auto_spawned: None };

    #[test]
    fn envelopes_never_carry_null_members() {
        assert_eq!(EMPTY.into_text(), "{}");
        assert_eq!(Payload::new(Value::Null), None);
        let error = ReturnResult::error(ToolError::new(ErrorCode::SlotNotFound, "No slot named 'x'."));
        assert_eq!(error.into_text(), r#"{"error":{"code":"slot_not_found","message":"No slot named 'x'."}}"#);
        assert_eq!(ReturnResult::payload(Payload::closed()).into_text(), r#"{"payload":{"closed":true}}"#);
    }

    #[test]
    fn the_first_text_block_becomes_the_payload_as_today() {
        let payload = |result: Value| match split(result).outcome {
            Outcome::Payload(payload) => Some(payload),
            Outcome::Empty | Outcome::Error(_) => None,
        };
        assert_eq!(payload(json!({"content":[{"type":"text","text":"{\"a\":1}"}]})), Payload::new(json!({"a":1})));
        assert_eq!(payload(json!({"content":[{"type":"text","text":"\"just a string\""}]})), Payload::new(json!("just a string")));
        assert_eq!(payload(json!({"content":[{"type":"text","text":"Done."}]})), Payload::new(json!("Done.")));
        assert_eq!(payload(json!({"content":[{"type":"text","text":"42"}]})), Payload::new(json!(42)));
        assert_eq!(payload(json!({"content":[{"type":"text","text":"null"}]})), None);
        assert_eq!(payload(json!({"content":[{"type":"text","text":null}]})), None);
        assert_eq!(payload(json!({"content":[]})), None);
    }

    #[test]
    fn later_blocks_and_flags_are_passed_through() {
        let image = json!({"type":"image","data":"aGk=","mimeType":"image/jpeg"});
        let image_first = split(json!({"content":[image.clone(), {"type":"text","text":"{\"camera\":\"c\"}"}], "isError": true}));
        assert_eq!(image_first.outcome, Outcome::Empty);
        assert_eq!(image_first.rest.len(), 2);
        let result = ToolResult::proxied(EMPTY, image_first.rest, image_first.is_error, None).into_json();
        assert_eq!(result, json!({"content":[{"type":"text","text":"{}"}, image, {"type":"text","text":"{\"camera\":\"c\"}"}], "isError": true}));
    }
}
