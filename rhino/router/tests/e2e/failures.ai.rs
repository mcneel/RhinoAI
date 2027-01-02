use std::fs;
use std::path::Path;
use std::time::{Duration, Instant, SystemTime};

use serde_json::json;

use crate::common::{FAKE_EARLY_MS_ENV, FAKE_MODE_ENV, RigError, SPAWN_TIMEOUT, files, process, state_db, wait};
use crate::{EXIT_BUDGET, PROCESS_EXIT, fake_log, rig, slot_of, spawn_gate};

fn same_file(reported: Option<String>, planted: &Path) -> bool {
    reported.is_some_and(|reported| fs::canonicalize(reported).ok() == fs::canonicalize(planted).ok())
}

#[test]
fn connection_failures_are_classified_by_checked_facts() {
    let rig = rig("classification").unwrap();
    let dropping = rig.user_rhino("8").unwrap();
    let departing = rig.user_rhino("8").unwrap();
    let unbinding = rig.user_rhino("8").unwrap();
    let crashing = rig.user_rhino("8").unwrap();
    files::crash_report(rig.home(), 99_999, SystemTime::now()).unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let slots = router.list_slots().unwrap();
    let slot = |pid: u32| slot_of(&slots, pid).unwrap().slot_id;
    let mut run = |pid: u32, script: &str| router.call_tool("run_python", json!({"slot": slot(pid), "script": script})).unwrap();

    let dropped = run(dropping.pid(), "drop");
    assert_eq!(dropped.code().as_deref(), Some("existing_rhino_unreachable"), "{:?}", dropped.result());
    assert_eq!(dropped.crash_report_path(), None, "a crash report was attached to a Rhino that is still running");

    let departed = run(departing.pid(), "gone");
    assert_eq!(departed.code().as_deref(), Some("rhino_closed"), "{:?}", departed.result());

    let unbound = run(unbinding.pid(), "unbind");
    assert_eq!(unbound.code().as_deref(), Some("listener_gone"), "{:?}", unbound.result());
    assert_eq!(unbound.crash_report_path(), None);

    let report = files::crash_report(rig.home(), crashing.pid(), SystemTime::now()).unwrap();
    let crashed = run(crashing.pid(), "crash");
    assert_eq!(crashed.code().as_deref(), Some("rhino_crashed"), "{:?}", crashed.result());
    if cfg!(target_os = "macos") {
        assert!(same_file(crashed.crash_report_path(), &report), "{:?}", crashed.result());
    }

    let left: Vec<String> = router.list_slots().unwrap().into_iter().map(|listed| listed.slot_id).collect();
    assert_eq!(left, vec![slot(dropping.pid())], "only the unreachable slot is kept");
    assert!(dropping.running() && departing.running() && unbinding.running());
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn a_tool_timeout_keeps_the_slot() {
    let rig = rig("tool-timeout").unwrap();
    let user = rig.user_rhino("8").unwrap();
    let mut router = rig.router(&["--tool-timeout", "1"], &[]).unwrap();
    let slot = slot_of(&router.list_slots().unwrap(), user.pid()).unwrap().slot_id;
    let started = Instant::now();
    let reply = router.call_tool("run_python", json!({"slot": slot, "script": "sleep:4000"})).unwrap();
    assert_eq!(reply.code().as_deref(), Some("tool_timeout"), "{:?}", reply.result());
    assert!(started.elapsed() < Duration::from_secs(3), "the timeout took {:?}", started.elapsed());
    assert!(router.list_slots().unwrap().iter().any(|listed| listed.slot_id == slot));
    assert_eq!(router.call_tool("get_selection", json!({"slot": slot})).unwrap().echo().unwrap().pid, user.pid());
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn a_foreign_listener_on_the_reserved_port_fails_the_spawn_and_survives() {
    let _gate = spawn_gate();
    let rig = rig("foreign-listener").unwrap();
    let mut router = rig.router(&["--startup-timeout", "8"], &[(FAKE_MODE_ENV, "slow_start:3000"), (FAKE_EARLY_MS_ENV, "0")]).unwrap();
    let tag = router.tag().to_owned();
    let spawn = router.send_tool("spawn_slot", json!({"version": "8"})).unwrap();
    let reserved = wait::require("the spawn reserves a port", Duration::from_secs(10), || state_db::launching_port(rig.home())).unwrap();
    let squatter = rig.foreign_listener(reserved).unwrap();

    let reply = router.tool_reply(spawn, SPAWN_TIMEOUT).unwrap();
    assert!(matches!(reply.code().as_deref(), Some("spawn_failed" | "startup_timeout")), "{:?}", reply.result());
    assert!(squatter.running(), "the router stopped a process it did not launch");
    assert!(router.list_slots().unwrap().is_empty());
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    assert!(squatter.running(), "the router stopped a process it did not launch");
    for fake in rig.fakes_tagged(&tag).unwrap() {
        process::wait_dead(fake.pid, PROCESS_EXIT).unwrap();
    }
    assert!(state_db::rows(rig.home()).unwrap().is_empty());
}

#[test]
fn startup_failures_name_their_cause() {
    let _gate = spawn_gate();
    let rig = rig("startup-failures").unwrap();

    let mut router = rig.router(&[], &[]).unwrap();
    for version in [json!("garbage"), json!(42)] {
        let reply = router.spawn_slot(version.clone()).unwrap();
        assert_eq!(reply.code().as_deref(), Some("rhino_not_installed"), "{version}: {:?}", reply.result());
        assert!(reply.message().unwrap().contains(&version.to_string().replace('"', "")), "{:?}", reply.result());
    }
    assert!(state_db::rows(rig.home()).unwrap().is_empty(), "a refused spawn leaves a row");
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());

    let mut router = rig.router(&["--startup-timeout", "5"], &[(FAKE_MODE_ENV, "exit_early:3")]).unwrap();
    let reply = router.spawn_slot(json!("8")).unwrap();
    assert_eq!(reply.code().as_deref(), Some("startup_timeout"), "{:?}", reply.result());
    assert!(router.list_slots().unwrap().is_empty());
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());

    let mut router = rig.router(&["--startup-timeout", "3"], &[(FAKE_MODE_ENV, "no_announce")]).unwrap();
    let tag = router.tag().to_owned();
    let reply = router.spawn_slot(json!("8")).unwrap();
    assert!(matches!(reply.code().as_deref(), Some("startup_timeout" | "spawn_failed")), "a Rhino that never announced itself was taken: {:?}", reply.result());
    for fake in rig.fakes_tagged(&tag).unwrap() {
        process::wait_dead(fake.pid, PROCESS_EXIT).unwrap();
    }
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());

    if cfg!(target_os = "macos") {
        let mut router = rig.router(&[], &[(FAKE_MODE_ENV, "refuse_spawn")]).unwrap();
        let lead = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
        let refused = router.spawn_slot(json!("8")).unwrap();
        assert_eq!(refused.code().as_deref(), Some("spawn_failed"), "{:?}", refused.result());
        assert!(refused.message().unwrap().contains("No new RhinoDoc appeared"), "the plugin's own message is kept");
        assert_eq!(router.list_slots().unwrap(), vec![lead]);
        assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    }
    assert!(state_db::rows(rig.home()).unwrap().is_empty());
    for fake in rig.fakes().unwrap() {
        process::wait_dead(fake.pid, PROCESS_EXIT).unwrap();
    }
}

#[test]
#[cfg_attr(not(target_os = "macos"), ignore = "only macOS puts several slots into one Rhino process")]
fn a_late_follower_listener_is_never_adopted() {
    let _gate = spawn_gate();
    let rig = rig("late-follower").unwrap();
    let mut router = rig.router(&["--startup-timeout", "3"], &[(FAKE_MODE_ENV, "slow_spawn:6000")]).unwrap();
    let lead = router.spawn_slot(json!("9")).unwrap().slot().unwrap();
    let late = router.spawn_slot(json!("9")).unwrap();
    assert!(late.code().is_some(), "the slow follower should have failed: {:?}", late.result());

    let late_port = wait::require("the slow document finally listens", Duration::from_secs(15), || {
        Ok(fake_log(&rig, lead.pid)?.and_then(|log| log.listening().into_iter().find(|port| *port != lead.port)))
    })
    .unwrap();
    wait::require("the late listener is taken or closed", Duration::from_secs(10), || {
        let slots = router.list_slots()?;
        let late_slot = slots.iter().find(|slot| (slot.pid, slot.port) == (lead.pid, late_port));
        if late_slot.is_some_and(|slot| slot.adopted) {
            return Err(RigError::new(format!("the late listener was adopted: {slots:?}")));
        }
        let closed = fake_log(&rig, lead.pid)?.is_some_and(|log| !log.listening().contains(&late_port));
        Ok((late_slot.is_some() || closed).then_some(()))
    })
    .unwrap();
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(lead.pid, PROCESS_EXIT).unwrap();
}
