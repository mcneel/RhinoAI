#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::domain::arguments::{SLOT, VERSION, close_slot_target, spawn_slot_version, split_slot};
use serde_json::Value;

fuzz_target!(|data: &[u8]| {
    let Ok(arguments) = serde_json::from_slice::<Value>(data) else {
        return;
    };
    let _ = spawn_slot_version(arguments.get(VERSION));
    let _ = close_slot_target(arguments.get(SLOT));
    let original = arguments.as_object().cloned();
    if let Ok((_, forwarded)) = split_slot(Some(arguments)) {
        assert!(!forwarded.contains_key(SLOT));
        if let Some(mut original) = original {
            original.remove(SLOT);
            assert_eq!(original, forwarded);
        }
    }
});
