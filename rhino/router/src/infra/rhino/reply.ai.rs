use serde_json::Value;

use crate::domain::plugin::{MalformedResult, PluginCallError, PluginResult, ReplyProblem};
use crate::domain::text::BODY_CHARS;

const SHOWN_BODY_BYTES: usize = 4 * BODY_CHARS + 4;
const UTF8_BOM: &[u8] = b"\xEF\xBB\xBF";

pub fn parse_reply(status: u16, content_type: Option<&str>, body: &[u8]) -> Result<PluginResult, PluginCallError> {
    if !(200..=299).contains(&status) {
        return Err(PluginCallError::Status { status, body: shown(body) });
    }
    parse_success(content_type, body).map_err(PluginCallError::Reply)
}

pub(super) fn media_type(content_type: &str) -> &str {
    content_type.split_once(';').map_or(content_type, |(media, _)| media).trim()
}

fn parse_success(content_type: Option<&str>, body: &[u8]) -> Result<PluginResult, ReplyProblem> {
    let body = body.strip_prefix(UTF8_BOM).unwrap_or(body);
    if body.trim_ascii().is_empty() {
        return Err(ReplyProblem::Empty);
    }
    let message = if is_event_stream(content_type, body) { event_stream_response(body)? } else { json(body)? };
    into_result(message, body)
}

fn is_event_stream(content_type: Option<&str>, body: &[u8]) -> bool {
    let declared = content_type.is_some_and(|value| media_type(value).eq_ignore_ascii_case("text/event-stream"));
    let start = body.trim_ascii_start();
    declared || start.starts_with(b"event:") || start.starts_with(b"data:")
}

fn json(body: &[u8]) -> Result<Value, ReplyProblem> {
    serde_json::from_slice(body).map_err(|error| ReplyProblem::NotJson { detail: error.to_string(), body: shown(body) })
}

fn event_stream_response(body: &[u8]) -> Result<Value, ReplyProblem> {
    let text = String::from_utf8_lossy(body);
    let mut not_json = None;
    let mut saw_data = false;
    for data in event_data(&text) {
        saw_data = true;
        match serde_json::from_str::<Value>(&data) {
            Ok(message) if is_response(&message) => return Ok(message),
            Ok(_) => {}
            Err(error) => {
                not_json.get_or_insert_with(|| ReplyProblem::NotJson { detail: error.to_string(), body: shown(data.as_bytes()) });
            }
        }
    }
    Err(match not_json {
        Some(problem) => problem,
        None if saw_data => ReplyProblem::NoResult { body: shown(body) },
        None => ReplyProblem::SseWithoutData { body: shown(body) },
    })
}

fn event_data(text: &str) -> Vec<String> {
    let mut events = Vec::new();
    let mut data: Option<String> = None;
    for line in text.split('\n') {
        let line = line.strip_suffix('\r').unwrap_or(line);
        if line.is_empty() {
            events.extend(data.take().filter(|event| !event.is_empty()));
            continue;
        }
        let Some(value) = line.strip_prefix("data:") else {
            continue;
        };
        let value = value.strip_prefix(' ').unwrap_or(value);
        match &mut data {
            Some(event) => {
                event.push('\n');
                event.push_str(value);
            }
            None => data = Some(value.to_owned()),
        }
    }
    events.extend(data.filter(|event| !event.is_empty()));
    events
}

fn is_response(message: &Value) -> bool {
    message.as_object().is_some_and(|object| object.contains_key("result") || object.get("error").is_some_and(|error| !error.is_null()))
}

fn into_result(message: Value, body: &[u8]) -> Result<PluginResult, ReplyProblem> {
    let Value::Object(mut message) = message else {
        return Err(ReplyProblem::NoResult { body: shown(body) });
    };
    if let Some(error) = message.remove("error").filter(|error| !error.is_null()) {
        return Err(ReplyProblem::RpcError { error: error.to_string() });
    }
    let Some(result) = message.remove("result") else {
        return Err(ReplyProblem::NoResult { body: shown(body) });
    };
    PluginResult::from_result(result).map_err(|MalformedResult(detail)| ReplyProblem::Malformed { detail, body: shown(body) })
}

fn shown(body: &[u8]) -> String {
    String::from_utf8_lossy(body.get(..SHOWN_BODY_BYTES).unwrap_or(body)).into_owned()
}
