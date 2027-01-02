use std::fmt;

use serde::Serialize;
use serde_json::Value;

use crate::domain::text::{ID_CHARS, excerpt};

#[derive(Clone, PartialEq, Eq, Hash, Debug, Serialize)]
pub struct RequestId(Value);

impl RequestId {
    pub fn parse(value: &Value) -> Option<RequestId> {
        match value {
            Value::Number(_) | Value::String(_) => Some(RequestId(value.clone())),
            Value::Null | Value::Bool(_) | Value::Array(_) | Value::Object(_) => None,
        }
    }
}

impl fmt::Display for RequestId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&excerpt(&self.0.to_string(), ID_CHARS))
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum Incoming {
    Request { id: RequestId, method: String, params: Option<Value> },
    Notification { method: String, params: Option<Value> },
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum FrameError {
    NotUtf8,
    NotJson { detail: String },
    Batch,
    NotAnObject,
    BadVersion,
    BadId,
    NoMethod,
}

impl fmt::Display for FrameError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            FrameError::NotUtf8 => f.write_str("the line is not UTF-8"),
            FrameError::NotJson { detail } => write!(f, "the line is not JSON: {detail}"),
            FrameError::Batch => f.write_str("batches are not supported"),
            FrameError::NotAnObject => f.write_str("the message is not a JSON object"),
            FrameError::BadVersion => f.write_str("\"jsonrpc\" is not \"2.0\""),
            FrameError::BadId => f.write_str("\"id\" is not a string or a number"),
            FrameError::NoMethod => f.write_str("the message has no string \"method\""),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum RpcCode {
    MethodNotFound,
    InvalidParams,
    Internal,
}

impl RpcCode {
    pub fn code(self) -> i64 {
        match self {
            RpcCode::MethodNotFound => -32_601,
            RpcCode::InvalidParams => -32_602,
            RpcCode::Internal => -32_603,
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Line(String);

impl Line {
    pub fn as_str(&self) -> &str {
        &self.0
    }
}

pub fn parse_line(line: &[u8]) -> Result<Option<Incoming>, FrameError> {
    if line.iter().all(u8::is_ascii_whitespace) {
        return Ok(None);
    }
    let text = std::str::from_utf8(line).map_err(|_| FrameError::NotUtf8)?;
    let mut message = match serde_json::from_str::<Value>(text) {
        Ok(Value::Object(message)) => message,
        Ok(Value::Array(_)) => return Err(FrameError::Batch),
        Ok(_) => return Err(FrameError::NotAnObject),
        Err(error) => return Err(FrameError::NotJson { detail: error.to_string() }),
    };
    if message.get("jsonrpc").and_then(Value::as_str) != Some("2.0") {
        return Err(FrameError::BadVersion);
    }
    let Some(Value::String(method)) = message.remove("method") else {
        return Err(FrameError::NoMethod);
    };
    let params = message.remove("params").filter(|params| !params.is_null());
    match message.get("id") {
        None => Ok(Some(Incoming::Notification { method, params })),
        Some(id) => {
            let id = RequestId::parse(id).ok_or(FrameError::BadId)?;
            Ok(Some(Incoming::Request { id, method, params }))
        }
    }
}

#[derive(Serialize)]
struct ResultReply<'a> {
    jsonrpc: &'static str,
    id: &'a RequestId,
    result: &'a Value,
}

#[derive(Serialize)]
struct ErrorReply<'a> {
    jsonrpc: &'static str,
    id: &'a RequestId,
    error: RpcError<'a>,
}

#[derive(Serialize)]
struct RpcError<'a> {
    code: i64,
    message: &'a str,
}

pub fn result_line(id: &RequestId, result: &Value) -> Line {
    encode(id, &ResultReply { jsonrpc: "2.0", id, result })
}

pub fn result_line_json(id: &RequestId, result: &str) -> Line {
    Line(format!(r#"{{"jsonrpc":"2.0","id":{},"result":{result}}}"#, id.0))
}

pub fn error_line(id: &RequestId, code: RpcCode, message: &str) -> Line {
    encode(id, &ErrorReply { jsonrpc: "2.0", id, error: RpcError { code: code.code(), message } })
}

fn encode(id: &RequestId, reply: &impl Serialize) -> Line {
    match serde_json::to_string(reply) {
        Ok(text) => Line(text),
        Err(error) => {
            log_error!("could not encode the reply to request {id}: {error}");
            let id = serde_json::to_string(id).unwrap_or_else(|_| "null".to_owned());
            Line(format!(r#"{{"jsonrpc":"2.0","id":{id},"error":{{"code":-32603,"message":"The router could not encode its reply."}}}}"#))
        }
    }
}
