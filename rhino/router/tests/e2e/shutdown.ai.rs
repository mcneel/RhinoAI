use std::thread;
use std::time::Duration;

use serde_json::json;

#[cfg(unix)]
use crate::common::process::Signal;
use crate::common::{Exit, Rig, RigError, RigResult, process, state_db, wait};
use crate::{EXIT_BUDGET, PROCESS_EXIT, fake_log, rig, slot_of, spawn_gate};

#[derive(Clone, Copy, Debug)]
enum Trigger {
    InputClosed,
    #[cfg(unix)]
    Signal(Signal),
}

#[cfg(unix)]
fn triggers() -> Vec<Trigger> {
    vec![Trigger::InputClosed, Trigger::Signal(Signal::Term), Trigger::Signal(Signal::Int), Trigger::Signal(Signal::Hup)]
}

#[cfg(not(unix))]
fn triggers() -> Vec<Trigger> {
    vec![Trigger::InputClosed]
}

fn check(holds: bool, what: &str) -> RigResult<()> {
    if holds { Ok(()) } else { Err(RigError::new(what)) }
}

fn exit_while_busy(rig: &Rig, trigger: Trigger) -> RigResult<()> {
    let mut router = rig.router(&["--startup-timeout", "60", "--tool-timeout", "60"], &[])?;
    let tag = router.tag().to_owned();
    let ready = router.spawn_slot(json!("8"))?.slot()?;
    router.send_tool("run_python", json!({"slot": ready.slot_id, "script": "sleep:30000"}))?;
    wait::require("the long call reaches the plugin", Duration::from_secs(10), || {
        Ok(fake_log(rig, ready.pid)?.filter(|log| !log.calls().is_empty()).map(|_| ()))
    })?;
    rig.home().set_launch_mode("slow_start:30000")?;
    router.send_tool("spawn_slot", json!({"version": "9"}))?;
    wait::require("a second Rhino is starting", Duration::from_secs(10), || Ok((rig.fakes_tagged(&tag)?.len() >= 2).then_some(())))?;
    let user = rig.user_rhino("9")?;
    check(slot_of(&router.list_slots()?, user.pid()).is_some_and(|slot| slot.adopted), "the user's Rhino is listed as adopted")?;

    let router_pid = router.pid();
    let exit: Exit = match trigger {
        Trigger::InputClosed => router.finish(EXIT_BUDGET)?,
        #[cfg(unix)]
        Trigger::Signal(signal) => router.stop_with(signal, EXIT_BUDGET)?,
    };
    check(exit.status.success(), &format!("the router exited with {}", exit.status))?;
    for fake in rig.fakes_tagged(&tag)? {
        process::wait_dead(fake.pid, PROCESS_EXIT)?;
    }
    check(user.running(), "the user's Rhino was stopped")?;
    let left: Vec<_> = state_db::rows(rig.home())?.into_iter().filter(|row| row.router_pid() == Some(i64::from(router_pid)) && !row.adopted()).collect();
    check(left.is_empty(), &format!("the router left its rows behind: {left:?}"))
}

#[test]
fn every_exit_path_stops_own_rhinos_within_budget() {
    let _gate = spawn_gate();
    let mut failures = Vec::new();
    for trigger in triggers() {
        let rig = rig(&format!("exit-{trigger:?}").to_lowercase().replace(['(', ')'], "")).unwrap();
        if let Err(error) = exit_while_busy(&rig, trigger) {
            rig.home().keep();
            failures.push(format!("{trigger:?}: {error}"));
        }
    }
    assert!(failures.is_empty(), "{}", failures.join("\n"));
}

#[test]
fn exit_stops_own_rhinos_while_another_process_locks_state_db() {
    let _gate = spawn_gate();
    let rig = rig("locked-db").unwrap();
    let mut router = rig.router(&["--tool-timeout", "60"], &[]).unwrap();
    let ready = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    router.send_tool("run_python", json!({"slot": ready.slot_id, "script": "sleep:30000"})).unwrap();
    wait::require("the long call reaches the plugin", Duration::from_secs(10), || {
        Ok(fake_log(&rig, ready.pid)?.filter(|log| !log.calls().is_empty()).map(|_| ()))
    })
    .unwrap();

    let lock = state_db::hold_write_lock(rig.home()).unwrap();
    router.send_tool("list_slots", json!({})).unwrap();
    thread::sleep(Duration::from_millis(300));
    let exit = router.finish(EXIT_BUDGET).unwrap();
    assert!(exit.status.success(), "the router exited with {}", exit.status);
    process::wait_dead(ready.pid, PROCESS_EXIT).unwrap();
    drop(lock);
}

#[test]
fn a_closed_stdout_shuts_the_router_down() {
    let _gate = spawn_gate();
    let rig = rig("closed-stdout").unwrap();
    let mut router = rig.router_with_closed_stdout(&[], &[]).unwrap();
    let tag = router.tag().to_owned();
    router.send_tool("run_python", json!({"script": "print(1)"})).unwrap();
    let status = router.wait_exit(Duration::from_secs(20)).unwrap();
    assert!(status.is_some_and(|status| status.success()), "the router outlived its client: {status:?}");
    let fakes = rig.fakes_tagged(&tag).unwrap();
    assert_eq!(fakes.len(), 1, "the slotless call started one Rhino before its reply failed");
    for fake in fakes {
        process::wait_dead(fake.pid, PROCESS_EXIT).unwrap();
    }
}
