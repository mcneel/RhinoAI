use std::time::{Duration, Instant};

use serde_json::json;

use crate::common::{FAKE_HEARTBEAT_MS_ENV, RigError, process, state_db, wait};
use crate::{EXIT_BUDGET, PROCESS_EXIT, fake_log, rig, slot_of, spawn_gate};

#[test]
fn spawn_list_and_close_round_trip() {
    let _gate = spawn_gate();
    let rig = rig("round-trip").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    assert!(router.list_slots().unwrap().is_empty());

    let eight = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    assert_eq!((eight.version.as_str(), eight.adopted), ("8", false));
    assert_eq!(eight.endpoint, format!("http://localhost:{}", eight.port));
    let nine = router.spawn_slot(json!(9)).unwrap().slot().unwrap();
    assert_eq!((nine.version.as_str(), nine.adopted), ("9", false));
    assert_ne!(nine.slot_id, eight.slot_id);

    let listed = router.list_slots().unwrap();
    assert_eq!(listed.len(), 2, "{listed:?}");
    assert!(listed.contains(&eight) && listed.contains(&nine), "{listed:?}");
    let echo = router.call_tool("list_objects", json!({"slot": eight.slot_id})).unwrap().echo().unwrap();
    assert_eq!((echo.pid, echo.port), (eight.pid, eight.port));

    let closed = router.close_slot(&eight.slot_id).unwrap();
    assert_eq!(closed.payload(), Some(json!({"closed": true})));
    process::wait_dead(eight.pid, PROCESS_EXIT).unwrap();
    assert_eq!(router.list_slots().unwrap(), vec![nine.clone()]);
    assert_eq!(router.close_slot(&eight.slot_id).unwrap().code().as_deref(), Some("slot_not_found"));

    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(nine.pid, PROCESS_EXIT).unwrap();
    assert!(state_db::rows(rig.home()).unwrap().is_empty());
}

#[test]
fn a_slot_name_never_moves_to_another_listener() {
    let _gate = spawn_gate();
    let rig = rig("names").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let first = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    process::kill(first.pid).unwrap();
    process::wait_dead(first.pid, PROCESS_EXIT).unwrap();
    assert!(router.list_slots().unwrap().iter().all(|slot| slot.slot_id != first.slot_id), "a dead Rhino's slot is still listed");

    let user = rig.user_rhino("8").unwrap();
    let second = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    let listed = router.list_slots().unwrap();
    assert!(slot_of(&listed, user.pid()).is_some());
    assert!(listed.iter().all(|slot| slot.slot_id != first.slot_id), "the name of a dead Rhino was handed to another one: {listed:?}");

    let reply = router.call_tool("list_objects", json!({"slot": first.slot_id})).unwrap();
    assert!(reply.code().is_some(), "a call for the dead Rhino's name was answered: {:?}", reply.result());
    for pid in [user.pid(), second.pid] {
        assert!(fake_log(&rig, pid).unwrap().unwrap().calls().is_empty(), "a call for the old name reached pid {pid}");
    }
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn close_refuses_adopted_and_other_session_slots() {
    let _gate = spawn_gate();
    let rig = rig("close-rules").unwrap();
    let user = rig.user_rhino("9").unwrap();
    let mut mine = rig.router(&[], &[]).unwrap();
    let mut theirs = rig.router(&[], &[]).unwrap();

    let adopted = slot_of(&mine.list_slots().unwrap(), user.pid()).unwrap();
    assert!(adopted.adopted);
    assert_eq!(mine.close_slot(&adopted.slot_id).unwrap().code().as_deref(), Some("cannot_close_adopted"));
    assert!(user.running());
    assert!(mine.list_slots().unwrap().contains(&adopted));

    let other = theirs.spawn_slot(json!("8")).unwrap().slot().unwrap();
    assert_eq!(mine.close_slot(&other.slot_id).unwrap().code().as_deref(), Some("cannot_close_other_session"));
    assert!(process::alive(other.pid), "a router stopped another session's Rhino");
    assert!(theirs.list_slots().unwrap().contains(&other));

    let unknown = mine.close_slot("no-such-slot").unwrap();
    assert_eq!(unknown.code().as_deref(), Some("slot_not_found"));
    let message = unknown.message().unwrap();
    assert!(message.contains("no-such-slot") && message.contains("list_slots"), "{message}");

    assert!(mine.finish(EXIT_BUDGET).unwrap().status.success());
    assert!(process::alive(other.pid) && user.running());
    assert!(theirs.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(other.pid, PROCESS_EXIT).unwrap();
    assert!(user.running(), "a router stopped the user's Rhino");
}

#[test]
fn closing_a_slot_whose_document_already_closed_stops_its_rhino_promptly() {
    let _gate = spawn_gate();
    let rig = rig("closed-document").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let slot = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    let reply = router.call_tool("run_python", json!({"slot": slot.slot_id, "script": "close_doc"})).unwrap();
    assert_eq!(reply.echo().unwrap().pid, slot.pid);
    wait::require("the closed document's listener stops", Duration::from_secs(10), || {
        Ok(fake_log(&rig, slot.pid)?.filter(|log| log.stopped_ports().contains(&(slot.port, true))).map(|_| ()))
    })
    .unwrap();

    let started = Instant::now();
    assert_eq!(router.close_slot(&slot.slot_id).unwrap().payload(), Some(json!({"closed": true})));
    let took = started.elapsed();
    assert!(took < Duration::from_secs(5), "close_slot took {took:?} although the Rhino had no listener left to ask to quit");
    process::wait_dead(slot.pid, PROCESS_EXIT).unwrap();
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn a_document_replace_keeps_the_slot_owned() {
    let _gate = spawn_gate();
    let rig = rig("document-replace").unwrap();
    let mut router = rig.router(&[], &[(FAKE_HEARTBEAT_MS_ENV, "1000")]).unwrap();
    let slot = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    let reply = router.call_tool("run_python", json!({"slot": slot.slot_id, "script": "replace_doc"})).unwrap();
    assert_eq!(reply.echo().unwrap().pid, slot.pid);
    wait::require("the plugin listens again after the document replace", Duration::from_secs(10), || {
        let log = fake_log(&rig, slot.pid)?;
        Ok(log.filter(|log| log.stopped_ports().contains(&(slot.port, true)) && log.listening().contains(&slot.port)).map(|_| ()))
    })
    .unwrap();

    let same = wait::require("the router lists the listener again", Duration::from_secs(20), || {
        let listed = router.list_slots()?;
        let same: Vec<_> = listed.into_iter().filter(|listed| (listed.pid, listed.port) == (slot.pid, slot.port)).collect();
        match same.as_slice() {
            [] => Ok(None),
            [only] if !only.adopted => Ok(Some(only.clone())),
            _ => Err(RigError::new(format!("the router's own Rhino came back adopted or twice: {same:?}"))),
        }
    })
    .unwrap();
    assert_eq!(router.close_slot(&same.slot_id).unwrap().payload(), Some(json!({"closed": true})));
    process::wait_dead(slot.pid, PROCESS_EXIT).unwrap();
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}
