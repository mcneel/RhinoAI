#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::infra::crash::ips;

fuzz_target!(|data: &[u8]| {
    let _ = ips::parse(data);
});
