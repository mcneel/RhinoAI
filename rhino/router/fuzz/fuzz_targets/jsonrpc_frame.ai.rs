#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::mcp::jsonrpc::parse_line;

fuzz_target!(|line: &[u8]| {
    let _ = parse_line(line);
});
