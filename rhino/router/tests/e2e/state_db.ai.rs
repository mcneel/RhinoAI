use std::time::{SystemTime, UNIX_EPOCH};

use rhino_mcp_router::infra::store::schema::ANIMALS;
use rusqlite::types::Value as Cell;
use serde_json::json;

use crate::common::process;
use crate::common::state_db::{self, CSHARP_STAMP, Row};
use crate::{EXIT_BUDGET, PROCESS_EXIT, rig, spawn_gate};

fn hour_ago_millis() -> i64 {
    let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |since| since.as_millis());
    i64::try_from(now).unwrap_or(i64::MAX).saturating_sub(3_600_000)
}

fn planted(slot_id: &str, version: &str, port: Option<i64>, pid: Option<i64>, status: &str) -> Row {
    let cell = |value: Option<i64>| value.map_or(Cell::Null, Cell::Integer);
    Row {
        slot_id: Cell::Text(slot_id.to_owned()),
        version: Cell::Text(version.to_owned()),
        port: cell(port),
        pid: cell(pid),
        status: Cell::Text(status.to_owned()),
        adopted: Cell::Integer(0),
        started_at: Cell::Integer(hour_ago_millis()),
        router_pid: Cell::Integer(i64::from(std::process::id())),
    }
}

#[test]
fn foreign_rows_and_stamps_are_tolerated() {
    let _gate = spawn_gate();
    let rig = rig("foreign-rows").unwrap();
    let home = rig.home();
    state_db::stamp_like_csharp(home).unwrap();
    let foreign = [
        planted(ANIMALS[0], "8", None, None, "ready"),
        planted(ANIMALS[1], "9", Some(10_999), Some(i64::from(std::process::id())), "suspended"),
        planted(ANIMALS[2], "WIP", Some(11_000), None, "launching"),
    ];
    for row in &foreign {
        state_db::insert(home, row).unwrap();
    }

    let mut router = rig.router(&[], &[]).unwrap();
    assert!(router.list_slots().unwrap().is_empty(), "foreign rows that are not ready listeners are not slots");
    let own = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    assert!(!ANIMALS[..3].contains(&own.slot_id.as_str()), "a name taken by a foreign row was reused: {own:?}");
    assert_eq!(router.list_slots().unwrap(), vec![own.clone()]);
    let rows = state_db::rows(home).unwrap();
    assert!(foreign.iter().all(|row| rows.contains(row)), "foreign rows were changed: {rows:?}");
    assert_eq!(state_db::meta(home).unwrap(), vec![("router_version".to_owned(), CSHARP_STAMP.to_owned())]);

    state_db::wipe_like_csharp(home).unwrap();
    let listed = router.list_slots().unwrap();
    assert_eq!(listed, vec![own.clone()], "the router's own slot did not come back after a wipe");
    assert_eq!(router.close_slot(&own.slot_id).unwrap().payload(), Some(json!({"closed": true})));
    process::wait_dead(own.pid, PROCESS_EXIT).unwrap();
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn the_csharp_meta_stamp_is_never_written() {
    let _gate = spawn_gate();
    let rig = rig("meta").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let own = router.spawn_slot(json!("8")).unwrap().slot().unwrap();
    assert_eq!(router.list_slots().unwrap(), vec![own.clone()]);
    assert_eq!(router.close_slot(&own.slot_id).unwrap().payload(), Some(json!({"closed": true})));
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    assert!(rig.home().state_db().exists());
    assert_eq!(state_db::meta(rig.home()).unwrap(), Vec::new(), "the router wrote into meta, which makes every C# router wipe the slots");
}
