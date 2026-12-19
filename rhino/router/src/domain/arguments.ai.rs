use std::fmt;

use serde_json::{Map, Value};

use super::errors::ArgumentError;
use super::slot::SlotArg;
use super::text::JsonKind;
use super::version::RequestedVersion;

pub const SLOT: &str = "slot";
pub const VERSION: &str = "version";

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum SplitError {
    NotAnObject(JsonKind),
    SlotNotAString(JsonKind),
}

impl fmt::Display for SplitError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            SplitError::NotAnObject(kind) => write!(f, "arguments are {kind}, not an object"),
            SplitError::SlotNotAString(kind) => write!(f, "`slot` is {kind}, not a string"),
        }
    }
}

pub fn split_slot(arguments: Option<Value>) -> Result<(SlotArg, Map<String, Value>), SplitError> {
    let mut arguments = match arguments {
        None | Some(Value::Null) => return Ok((SlotArg::Omitted, Map::new())),
        Some(Value::Object(arguments)) => arguments,
        Some(other) => return Err(SplitError::NotAnObject(JsonKind::of(&other))),
    };
    let slot = match arguments.remove(SLOT) {
        None | Some(Value::Null) => SlotArg::Omitted,
        Some(Value::String(name)) if name.is_empty() => SlotArg::Omitted,
        Some(Value::String(name)) => SlotArg::Named(name),
        Some(other) => return Err(SplitError::SlotNotAString(JsonKind::of(&other))),
    };
    Ok((slot, arguments))
}

pub fn object(arguments: Option<&Value>) -> Result<Option<&Map<String, Value>>, ArgumentError> {
    match arguments {
        None | Some(Value::Null) => Ok(None),
        Some(Value::Object(arguments)) => Ok(Some(arguments)),
        Some(other) => Err(ArgumentError::NotAnObject { got: JsonKind::of(other) }),
    }
}

pub fn spawn_slot_version(value: Option<&Value>) -> Result<Option<RequestedVersion>, ArgumentError> {
    match coerced_text(VERSION, value)? {
        Some(text) if !text.trim().is_empty() => Ok(Some(RequestedVersion::parse(&text))),
        Some(_) | None => Ok(None),
    }
}

pub fn close_slot_target(value: Option<&Value>) -> Result<String, ArgumentError> {
    coerced_text(SLOT, value)?.ok_or(ArgumentError::Missing { name: SLOT })
}

fn coerced_text(name: &'static str, value: Option<&Value>) -> Result<Option<String>, ArgumentError> {
    match value {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(text)) => Ok(Some(text.clone())),
        Some(Value::Number(number)) => Ok(Some(number.to_string())),
        Some(Value::Bool(flag)) => Ok(Some(flag.to_string())),
        Some(other) => Err(ArgumentError::WrongType { name, expected: "a string", got: JsonKind::of(other) }),
    }
}

#[cfg(test)]
mod tests {
    use serde_json::json;

    use super::{SplitError, close_slot_target, spawn_slot_version, split_slot};
    use crate::domain::slot::SlotArg;
    use crate::domain::text::JsonKind;
    use crate::domain::version::{RequestedVersion, RhinoVersion};

    #[test]
    fn slot_is_removed_and_everything_else_is_forwarded_verbatim() {
        let sent = serde_json::from_str(r#"{"slot":"aardvark","limit":123456789012345678901234,"nested":{"a":[1e-7,480.0]}}"#).unwrap();
        let (slot, rest) = split_slot(Some(sent)).unwrap();
        assert_eq!(slot, SlotArg::Named("aardvark".to_owned()));
        assert_eq!(serde_json::to_string(&rest).unwrap(), r#"{"limit":123456789012345678901234,"nested":{"a":[1e-7,480.0]}}"#);
    }

    #[test]
    fn empty_and_null_slots_are_omitted_and_other_types_are_refused() {
        assert_eq!(split_slot(None).unwrap().0, SlotArg::Omitted);
        assert_eq!(split_slot(Some(json!({"slot": ""}))).unwrap().0, SlotArg::Omitted);
        assert_eq!(split_slot(Some(json!({"slot": null}))).unwrap().0, SlotArg::Omitted);
        assert_eq!(split_slot(Some(json!({"slot": 7}))), Err(SplitError::SlotNotAString(JsonKind::Number)));
        assert_eq!(split_slot(Some(json!("text"))), Err(SplitError::NotAnObject(JsonKind::String)));
    }

    #[test]
    fn router_tool_arguments_coerce_scalars_to_text() {
        assert_eq!(spawn_slot_version(Some(&json!(8))), Ok(Some(RequestedVersion::Known(RhinoVersion::Eight))));
        assert_eq!(spawn_slot_version(Some(&json!("  "))), Ok(None));
        assert_eq!(spawn_slot_version(Some(&json!(true))), Ok(Some(RequestedVersion::Unknown("true".to_owned()))));
        assert!(spawn_slot_version(Some(&json!(["9"]))).is_err());
        assert_eq!(close_slot_target(Some(&json!(7))), Ok("7".to_owned()));
        assert!(close_slot_target(None).is_err());
    }
}
