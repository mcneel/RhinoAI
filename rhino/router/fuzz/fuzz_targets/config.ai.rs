#![no_main]

use std::collections::BTreeMap;
use std::ffi::OsString;
use std::path::Path;

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::config::Config;

fuzz_target!(|data: &[u8]| {
    let text = String::from_utf8_lossy(data);
    let mut lines = text.split('\n');
    let args: Vec<OsString> = lines.next().unwrap_or_default().split(' ').map(OsString::from).collect();
    let env: BTreeMap<OsString, OsString> =
        lines.filter_map(|line| line.split_once('=')).map(|(key, value)| (OsString::from(key), OsString::from(value))).collect();
    let _ = Config::parse(&args, &env, Some(Path::new("/app-data")));
});
