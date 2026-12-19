use std::fs;
use std::time::Duration;

use serde_json::{Value, json};

use crate::common::wait;
use crate::{EXIT_BUDGET, rig};

fn initialize_params(version: &str) -> Value {
    json!({"protocolVersion": version, "capabilities": {}, "clientInfo": {"name": "e2e", "version": "1"}})
}

#[test]
fn initialize_negotiates_the_protocol_version() {
    let rig = rig("initialize").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let tools = router.result("tools/list", json!({})).unwrap();
    assert!(tools["tools"].as_array().is_some_and(|tools| !tools.is_empty()), "tools/list works before initialize");
    for version in ["2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"] {
        let result = router.result("initialize", initialize_params(version)).unwrap();
        assert_eq!(result["protocolVersion"], version);
        assert_eq!(result["serverInfo"]["name"], "rhino-mcp-router");
        assert!(result["capabilities"]["tools"].is_object(), "{result}");
    }
    let result = router.result("initialize", initialize_params("1999-01-01")).unwrap();
    assert_eq!(result["protocolVersion"], "2025-11-25");
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn malformed_frames_get_no_reply_and_the_session_continues() {
    let rig = rig("malformed").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let frames: [&[u8]; 12] = [
        b"\n",
        b"   \t \n",
        b"not json\n",
        b"[]\n",
        b"[{\"jsonrpc\":\"2.0\",\"id\":90,\"method\":\"ping\"}]\n",
        b"{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"ping\"}\n",
        b"{\"id\":91,\"method\":\"ping\"}\n",
        b"{\"jsonrpc\":\"1.0\",\"id\":92,\"method\":\"ping\"}\n",
        b"{\"jsonrpc\":\"2.0\",\"id\":93,\n",
        b"\xff\xfe{\"jsonrpc\":\"2.0\",\"id\":94,\"method\":\"ping\"}\n",
        b"{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n",
        b"{\"jsonrpc\":\"2.0\",\"id\":95,\"result\":{}}\n",
    ];
    for frame in frames {
        router.send_raw(frame).unwrap();
    }
    router.send_raw(b"{\"jsonrpc\":\"2.0\",\"id\":\"text-id\",\"method\":\"ping\"}\n").unwrap();
    let ping = router.request("ping", json!({})).unwrap();
    assert_eq!(ping["result"], json!({}));
    let tools = router.result("tools/list", json!({})).unwrap();
    assert!(tools["tools"].as_array().is_some_and(|tools| !tools.is_empty()));
    wait::require("the string id is answered", Duration::from_secs(5), || Ok(router.answered_ids().contains(&"\"text-id\"".to_owned()).then_some(()))).unwrap();
    let mut answered = router.answered_ids();
    answered.sort();
    assert_eq!(answered, ["\"text-id\"", "1", "2"], "only well-formed requests get replies");
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn unknown_methods_and_tools_get_protocol_errors() {
    let rig = rig("protocol-errors").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    for method in ["resources/list", "prompts/list", "completion/complete", "no/such/method"] {
        let response = router.request(method, json!({})).unwrap();
        assert_eq!(response["error"]["code"], -32601, "{method}: {response}");
    }
    for name in ["LIST_SLOTS", "_router_quit_app", "_router_spawn_listener", "no_such_tool"] {
        let response = router.request("tools/call", json!({"name": name, "arguments": {}})).unwrap();
        assert_eq!(response["error"]["code"], -32602, "{name}: {response}");
    }
    let nameless = router.request("tools/call", json!({"arguments": {}})).unwrap();
    assert_eq!(nameless["error"]["code"], -32602, "{nameless}");
    assert_eq!(router.request("ping", json!({})).unwrap()["result"], json!({}));
    assert_eq!(router.request("logging/setLevel", json!({"level": "debug"})).unwrap()["result"], json!({}));
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn stdout_carries_only_json_rpc_lines() {
    let rig = rig("stdout").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let stderr_log = router.stderr_log().to_path_buf();
    router.initialize().unwrap();
    router.notify("notifications/initialized", json!({})).unwrap();
    router.result("tools/list", json!({})).unwrap();
    assert!(router.list_slots().unwrap().is_empty());
    assert_eq!(router.spawn_slot(json!("garbage")).unwrap().code().as_deref(), Some("rhino_not_installed"));
    assert_eq!(router.close_slot("nobody").unwrap().code().as_deref(), Some("slot_not_found"));
    router.send_raw(b"garbage\n").unwrap();
    router.request("ping", json!({})).unwrap();
    let exit = router.finish(EXIT_BUDGET).unwrap();
    assert!(exit.status.success());
    assert!(fs::metadata(&stderr_log).unwrap().len() > 0, "the router logs, and only to stderr");
}
