use std::thread;
use std::time::Duration;

use serde_json::{Value, json};

use crate::common::{Echo, RequestId, SPAWN_TIMEOUT, ToolReply, process, wait};
use crate::{EXIT_BUDGET, PROCESS_EXIT, fake_log, rig, slot_of, spawn_gate};

#[test]
fn arguments_reach_the_plugin_verbatim_minus_slot() {
    let rig = rig("arguments").unwrap();
    let user = rig.user_rhino("8").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let slot = slot_of(&router.list_slots().unwrap(), user.pid()).unwrap().slot_id;

    let sent: Value = serde_json::from_str(
        r#"{"layer": null, "limit": "480", "includeHidden": "false", "ratio": 1e-7, "big": 12345678901234567890,
            "decimal": 480.5, "unknownArgument": [1, {"nested": [true, null]}], "wires": [{"from": "a", "to": "b"}]}"#,
    )
    .unwrap();
    let mut with_slot = sent.clone();
    with_slot["slot"] = json!(slot);
    let echo = router.call_tool("list_objects", with_slot).unwrap().echo().unwrap();
    assert_eq!(echo.arguments, sent);

    for omitted in [json!(""), Value::Null] {
        let echo = router.call_tool("list_objects", json!({"slot": omitted, "limit": 3})).unwrap().echo().unwrap();
        assert_eq!((echo.pid, echo.arguments), (user.pid(), json!({"limit": 3})), "slot {omitted} means no slot");
    }
    let absent = router.request("tools/call", json!({"name": "list_objects"})).unwrap();
    assert_eq!(ToolReply::from_response(&absent).unwrap().echo().unwrap().arguments, json!({}));

    let numeric_slot = router.call_tool("list_objects", json!({"slot": 5})).unwrap();
    assert_eq!(numeric_slot.code().as_deref(), Some("invalid_argument"));
    assert!(numeric_slot.message().unwrap().contains(&slot), "the error names the running slots");
    let text_arguments = router.request("tools/call", json!({"name": "list_objects", "arguments": "limit=3"})).unwrap();
    assert_eq!(ToolReply::from_response(&text_arguments).unwrap().code().as_deref(), Some("invalid_argument"));
    assert!(fake_log(&rig, user.pid()).unwrap().unwrap().calls().len() == 4, "refused calls never reach the plugin");
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn plugin_results_keep_every_block_and_the_error_flag() {
    let rig = rig("results").unwrap();
    let user = rig.user_rhino("8").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let slot = slot_of(&router.list_slots().unwrap(), user.pid()).unwrap().slot_id;
    let mut run = |script: &str| router.call_tool("run_python", json!({"slot": slot, "script": script})).unwrap();

    let multi = run("multi");
    assert!(!multi.is_error());
    assert_eq!(multi.payload(), Some(json!({"message": "two blocks"})));
    assert_eq!(multi.blocks().len(), 2, "{:?}", multi.result());
    assert_eq!(serde_json::from_str::<Value>(multi.blocks()[1]["text"].as_str().unwrap()).unwrap()["pid"], user.pid());
    assert_eq!(multi.result()["structuredContent"], json!({"answer": 42}));

    let failed = run("iserror");
    assert!(failed.is_error(), "{:?}", failed.result());
    assert_eq!(failed.payload(), Some(json!({"error": "Bad argument", "message": "nope", "guidance": "fix it"})));
    assert_eq!(failed.blocks().len(), 2, "the data behind a failure is kept: {:?}", failed.result());

    let image_first = run("image_first");
    assert_eq!((image_first.payload(), image_first.blocks().len()), (None, 3), "{:?}", image_first.result());
    assert_eq!(image_first.blocks()[1]["type"], "image");

    let empty = run("empty");
    assert_eq!((empty.payload(), empty.blocks().len(), empty.is_error()), (None, 1, false));

    assert_eq!(run("sse").echo().unwrap().pid, user.pid());
    for (script, code) in [
        ("rpc_error", "tool_call_failed"),
        ("no_result", "tool_call_failed"),
        ("sse_nodata", "tool_call_failed"),
        ("html", "tool_call_failed"),
        ("empty_body", "tool_call_failed"),
        ("status:500", "plugin_http_error"),
    ] {
        let reply = run(script);
        assert_eq!(reply.code().as_deref(), Some(code), "{script}: {:?}", reply.result());
        assert!(reply.is_error(), "{script}");
    }

    let viewport = router.call_tool("get_viewport_image", json!({"slot": slot})).unwrap();
    assert_eq!(viewport.echo().unwrap().pid, user.pid());
    assert_eq!(viewport.blocks().len(), 2, "{:?}", viewport.result());
    assert_eq!(viewport.blocks()[1], json!({"type": "image", "data": "aGVsbG8=", "mimeType": "image/jpeg"}));
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn slotless_calls_follow_the_default_ladder_and_report_auto_spawns() {
    let _gate = spawn_gate();
    let rig = rig("ladder").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let first = router.call_tool_within("run_python", json!({"script": "print(1)"}), SPAWN_TIMEOUT).unwrap();
    let spawned = first.auto_spawned().expect("the first slotless call starts a Rhino and says so");
    assert_eq!(spawned["version"], "8");
    assert!(spawned["reason"].as_str().unwrap().contains("run_python"), "{spawned}");
    let own = first.echo().unwrap();

    let second = router.call_tool("run_python", json!({"script": "print(2)"})).unwrap();
    assert_eq!(second.auto_spawned(), None);
    assert_eq!((second.echo().unwrap().pid, second.echo().unwrap().port), (own.pid, own.port));
    let explicit = router.call_tool("run_python", json!({"slot": spawned["slotId"], "script": "print(3)"})).unwrap();
    assert_eq!((explicit.auto_spawned(), explicit.echo().unwrap().pid), (None, own.pid));

    let user = rig.user_rhino("8").unwrap();
    let adopted = slot_of(&router.list_slots().unwrap(), user.pid()).unwrap();
    assert_eq!(router.call_tool("run_python", json!({"script": "print(4)"})).unwrap().echo().unwrap().pid, own.pid, "the sticky slot wins");
    router.call_tool("get_selection", json!({"slot": adopted.slot_id})).unwrap().echo().unwrap();
    assert_eq!(
        router.call_tool("run_python", json!({"script": "print(5)"})).unwrap().echo().unwrap().pid,
        user.pid(),
        "an explicit call moves the sticky slot"
    );

    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(own.pid, PROCESS_EXIT).unwrap();
}

#[test]
fn g2_tools_refuse_an_incompatible_explicit_slot() {
    let rig = rig("g2-pin").unwrap();
    let eight = rig.user_rhino("8").unwrap();
    let nine = rig.user_rhino("9").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let eight_slot = slot_of(&router.list_slots().unwrap(), eight.pid()).unwrap().slot_id;

    let refused = router.call_tool("g2_start", json!({"slot": eight_slot})).unwrap();
    assert_eq!(refused.code().as_deref(), Some("wrong_rhino_version"));
    assert!(fake_log(&rig, eight.pid()).unwrap().unwrap().calls().is_empty(), "a refused call reached the plugin");
    assert_eq!(router.call_tool("g2_start", json!({})).unwrap().echo().unwrap().pid, nine.pid(), "a slotless g2 call picks the 9 family");
    assert_eq!(router.call_tool("g1_start", json!({"slot": eight_slot})).unwrap().echo().unwrap().pid, eight.pid(), "g1 tools are not pinned");
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn concurrent_slotless_calls_share_one_spawn() {
    let _gate = spawn_gate();
    let rig = rig("single-flight").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let ids: Vec<RequestId> = (0..4).map(|index| router.send_tool("run_python", json!({"script": format!("print({index})")})).unwrap()).collect();
    let replies: Vec<ToolReply> = ids.iter().map(|id| router.tool_reply(*id, SPAWN_TIMEOUT).unwrap()).collect();
    let echoes: Vec<Echo> = replies.iter().map(|reply| reply.echo().unwrap()).collect();
    assert!(echoes.windows(2).all(|pair| (pair[0].pid, pair[0].port) == (pair[1].pid, pair[1].port)), "{echoes:?}");
    assert_eq!(replies.iter().filter(|reply| reply.auto_spawned().is_some()).count(), 1);
    assert_eq!(rig.fakes_of(&router).unwrap().len(), 1, "one Rhino was launched");
    assert_eq!(router.list_slots().unwrap().len(), 1);
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn cancelled_requests_get_no_reply() {
    let rig = rig("cancel").unwrap();
    let user = rig.user_rhino("8").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let slot = slot_of(&router.list_slots().unwrap(), user.pid()).unwrap().slot_id;
    let slow = router.send_tool("run_python", json!({"slot": slot, "script": "sleep:1500"})).unwrap();
    wait::require("the slow call reaches the plugin", Duration::from_secs(10), || {
        Ok(fake_log(&rig, user.pid())?.filter(|log| log.calls().iter().any(|call| call.arguments["script"] == "sleep:1500")).map(|_| ()))
    })
    .unwrap();
    router.notify("notifications/cancelled", json!({"requestId": slow.json(), "reason": "e2e"})).unwrap();
    assert_eq!(router.request("ping", json!({})).unwrap()["result"], json!({}));
    thread::sleep(Duration::from_millis(2_500));
    assert!(!router.has_response(slow), "a cancelled request was answered");
    assert_eq!(router.call_tool("get_selection", json!({"slot": slot})).unwrap().echo().unwrap().pid, user.pid());
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}
