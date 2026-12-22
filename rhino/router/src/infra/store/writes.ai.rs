use rusqlite::{Connection, params};

use crate::domain::errors::StoreError;
use crate::domain::ids::{Listener, Pid, Port, SlotId};
use crate::domain::row::{RowState, SlotRow};
use crate::domain::slot::SlotOrigin;
use crate::domain::version::SlotVersion;

pub fn insert(connection: &Connection, row: &SlotRow) -> Result<(), StoreError> {
    let (status, pid, port) = match row.state {
        RowState::Launching { port } => ("launching", None, port),
        RowState::Ready(listener) => ("ready", Some(listener.pid), Some(listener.port)),
    };
    connection.execute(
        "INSERT INTO slots(slot_id, version, port, pid, status, adopted, started_at, router_pid) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)",
        params![
            row.id.as_str(),
            row.version.as_str(),
            port.map(Port::to_i64),
            pid.map(Pid::to_i64),
            status,
            adopted_flag(row.origin),
            row.started_at.raw(),
            row.owner.to_i64()
        ],
    )?;
    Ok(())
}

pub fn set_launching_pid(connection: &Connection, id: &SlotId, owner: Pid, pid: Pid) -> Result<bool, StoreError> {
    let changed = connection.execute(
        "UPDATE slots SET pid = ?1 WHERE slot_id = ?2 AND router_pid = ?3 AND status = 'launching' COLLATE NOCASE",
        params![pid.to_i64(), id.as_str(), owner.to_i64()],
    )?;
    Ok(changed > 0)
}

pub fn mark_ready(connection: &Connection, id: &SlotId, owner: Pid, listener: Listener) -> Result<bool, StoreError> {
    let changed = connection.execute(
        "UPDATE slots SET status = 'ready', pid = ?1, port = ?2 WHERE slot_id = ?3 AND router_pid = ?4 AND status = 'launching' COLLATE NOCASE",
        params![listener.pid.to_i64(), listener.port.to_i64(), id.as_str(), owner.to_i64()],
    )?;
    Ok(changed > 0)
}

pub fn claim(connection: &Connection, id: &SlotId, listener: Listener, owner: Pid, version: &SlotVersion) -> Result<bool, StoreError> {
    let changed = connection.execute(
        "UPDATE slots SET adopted = 0, router_pid = ?1, version = ?2 WHERE slot_id = ?3 AND pid = ?4 AND port = ?5 AND status = 'ready' COLLATE NOCASE",
        params![owner.to_i64(), version.as_str(), id.as_str(), listener.pid.to_i64(), listener.port.to_i64()],
    )?;
    Ok(changed > 0)
}

pub fn rehome(connection: &Connection, id: &SlotId, listener: Listener, owner: Pid) -> Result<bool, StoreError> {
    let changed = connection.execute(
        "UPDATE slots SET adopted = 1, router_pid = ?1 WHERE slot_id = ?2 AND pid = ?3 AND port = ?4 AND status = 'ready' COLLATE NOCASE",
        params![owner.to_i64(), id.as_str(), listener.pid.to_i64(), listener.port.to_i64()],
    )?;
    Ok(changed > 0)
}

pub fn delete_ready(connection: &Connection, id: &SlotId, listener: Listener) -> Result<bool, StoreError> {
    let deleted = connection.execute(
        "DELETE FROM slots WHERE slot_id = ?1 AND pid = ?2 AND port = ?3 AND status = 'ready' COLLATE NOCASE",
        params![id.as_str(), listener.pid.to_i64(), listener.port.to_i64()],
    )?;
    Ok(deleted > 0)
}

pub fn delete_launching(connection: &Connection, id: &SlotId, owner: Pid) -> Result<bool, StoreError> {
    let deleted = connection
        .execute("DELETE FROM slots WHERE slot_id = ?1 AND router_pid = ?2 AND status = 'launching' COLLATE NOCASE", params![id.as_str(), owner.to_i64()])?;
    Ok(deleted > 0)
}

pub fn delete_listener(connection: &Connection, listener: Listener) -> Result<usize, StoreError> {
    let deleted = connection.execute(
        "DELETE FROM slots WHERE pid = ?1 AND port = ?2 AND status = 'ready' COLLATE NOCASE",
        params![listener.pid.to_i64(), listener.port.to_i64()],
    )?;
    Ok(deleted)
}

fn adopted_flag(origin: SlotOrigin) -> i64 {
    match origin {
        SlotOrigin::Spawned => 0,
        SlotOrigin::Adopted => 1,
    }
}
