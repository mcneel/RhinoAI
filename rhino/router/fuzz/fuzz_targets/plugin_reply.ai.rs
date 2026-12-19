#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::domain::envelope::{PluginSplit, ReturnResult, ToolResult};
use rhino_mcp_router::infra::rhino::reply::parse_reply;

fuzz_target!(|data: &[u8]| {
    let Some((head, body)) = data.split_first_chunk::<3>() else {
        return;
    };
    let status = u16::from_le_bytes([head[0], head[1]]);
    let content_type = match head[2] % 3 {
        0 => None,
        1 => Some("application/json"),
        _ => Some("text/event-stream"),
    };
    if let Ok(result) = parse_reply(status, content_type, body) {
        let split = PluginSplit::from_result(result);
        let envelope = ReturnResult { outcome: split.outcome, auto_spawned: None };
        let _ = ToolResult::proxied(envelope, split.rest, split.is_error, split.structured_content).into_json();
    }
});
