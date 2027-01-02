#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::domain::listener_file::{ListenerFileKind, ListenerFileName, ListenerNotice};
use serde_json::json;

fuzz_target!(|data: &[u8]| {
    let _ = ListenerFileName::parse(&String::from_utf8_lossy(data));
    if let Ok(notice) = ListenerNotice::parse(data) {
        let name = ListenerFileKind::Announcement.file_name(notice.listener);
        assert_eq!(ListenerFileName::parse(&name).and_then(|name| name.listener), Some(notice.listener));
        let rewritten = json!({"v": 1, "pid": notice.listener.pid.get(), "port": notice.listener.port.get(), "version": notice.version.as_str()});
        assert_eq!(ListenerNotice::parse(rewritten.to_string().as_bytes()), Ok(notice));
    }
});
