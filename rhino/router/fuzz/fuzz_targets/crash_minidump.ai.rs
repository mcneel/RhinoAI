#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::infra::crash::minidump;

fuzz_target!(|data: &[u8]| {
    let _ = minidump::parse(data);
});
