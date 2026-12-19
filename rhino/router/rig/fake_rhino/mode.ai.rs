use std::time::Duration;

use crate::common::{FAKE_MODE_ENV, RigError, RigResult};

#[derive(Clone, Copy, PartialEq, Eq, Debug, Default)]
pub enum CallMode {
    #[default]
    Normal,
    Sleep(Duration),
    Drop,
    Gone,
    Unbind,
    Crash,
    IsError,
    ImageFirst,
    Empty,
    Multi,
    Html,
    Sse,
    SseNoData,
    Status(u16),
    RpcError,
    NoResult,
    EmptyBody,
    ReplaceDoc,
    CloseDoc,
}

impl CallMode {
    pub fn parse(token: &str) -> Option<CallMode> {
        let (name, value) = token.split_once(':').map_or((token, None), |(name, value)| (name, Some(value)));
        let mode = match (name, value) {
            ("normal", None) => CallMode::Normal,
            ("sleep", Some(millis)) => CallMode::Sleep(Duration::from_millis(millis.parse().ok()?)),
            ("drop", None) => CallMode::Drop,
            ("gone", None) => CallMode::Gone,
            ("unbind", None) => CallMode::Unbind,
            ("crash", None) => CallMode::Crash,
            ("iserror", None) => CallMode::IsError,
            ("image_first", None) => CallMode::ImageFirst,
            ("empty", None) => CallMode::Empty,
            ("multi", None) => CallMode::Multi,
            ("html", None) => CallMode::Html,
            ("sse", None) => CallMode::Sse,
            ("sse_nodata", None) => CallMode::SseNoData,
            ("status", Some(code)) => CallMode::Status(code.parse().ok().filter(|code| (100..600).contains(code))?),
            ("rpc_error", None) => CallMode::RpcError,
            ("no_result", None) => CallMode::NoResult,
            ("empty_body", None) => CallMode::EmptyBody,
            ("replace_doc", None) => CallMode::ReplaceDoc,
            ("close_doc", None) => CallMode::CloseDoc,
            _ => return None,
        };
        Some(mode)
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug, Default)]
pub struct Behavior {
    pub call: CallMode,
    pub slow_start: Option<Duration>,
    pub slow_spawn: Option<Duration>,
    pub refuse_spawn: bool,
    pub no_announce: bool,
    pub foreign: bool,
    pub exit_early: Option<u8>,
}

impl Behavior {
    pub fn parse(mode: &str) -> RigResult<Behavior> {
        let mut behavior = Behavior::default();
        let mut call = None;
        for token in mode.split(',').map(str::trim).filter(|token| !token.is_empty()) {
            let bad = || RigError::new(format!("{FAKE_MODE_ENV}: '{token}' is not a fake Rhino mode"));
            match token.split_once(':') {
                Some(("slow_start", millis)) => behavior.slow_start = Some(Duration::from_millis(millis.parse().map_err(|_| bad())?)),
                Some(("slow_spawn", millis)) => behavior.slow_spawn = Some(Duration::from_millis(millis.parse().map_err(|_| bad())?)),
                Some(("exit_early", code)) => behavior.exit_early = Some(code.parse().map_err(|_| bad())?),
                None if token == "refuse_spawn" => behavior.refuse_spawn = true,
                None if token == "no_announce" => behavior.no_announce = true,
                None if token == "foreign" => behavior.foreign = true,
                _ => {
                    if call.replace(CallMode::parse(token).ok_or_else(bad)?).is_some() {
                        return Err(RigError::new(format!("{FAKE_MODE_ENV}: '{mode}' names more than one call mode")));
                    }
                }
            }
        }
        behavior.call = call.unwrap_or_default();
        Ok(behavior)
    }
}
