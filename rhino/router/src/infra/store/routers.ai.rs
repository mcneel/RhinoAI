use rusqlite::{Connection, OptionalExtension, params};

use crate::domain::errors::StoreError;
use crate::domain::ids::{Pid, ProcessIdentity, ProcessStart};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct LaunchRecord {
    pub pid: Pid,
    pub router: Pid,
}

pub fn register(connection: &Connection, router: ProcessIdentity) -> Result<(), StoreError> {
    let current = connection
        .prepare_cached("SELECT start FROM rust_routers WHERE pid = ?1")?
        .query_row(params![router.pid.to_i64()], |row| row.get::<_, i64>(0))
        .optional()?;
    if current != Some(router.start.to_db()) {
        connection.execute(
            "INSERT INTO rust_routers(pid, start) VALUES(?1, ?2) ON CONFLICT(pid) DO UPDATE SET start = excluded.start",
            params![router.pid.to_i64(), router.start.to_db()],
        )?;
    }
    Ok(())
}

pub fn registered(connection: &Connection) -> Result<Vec<ProcessIdentity>, StoreError> {
    let mut statement = connection.prepare_cached("SELECT pid, start FROM rust_routers")?;
    let pairs = statement.query_map([], |row| Ok((row.get::<_, i64>(0)?, row.get::<_, i64>(1)?)))?.collect::<rusqlite::Result<Vec<_>>>()?;
    Ok(pairs.into_iter().filter_map(|(pid, start)| Some(ProcessIdentity { pid: Pid::from_i64(pid).ok()?, start: ProcessStart::from_db(start) })).collect())
}

pub fn forget(connection: &Connection, router: Pid) -> Result<(), StoreError> {
    connection.execute("DELETE FROM rust_launches WHERE router_pid = ?1", params![router.to_i64()])?;
    connection.execute("DELETE FROM rust_routers WHERE pid = ?1", params![router.to_i64()])?;
    Ok(())
}

pub fn record_launch(connection: &Connection, launch: LaunchRecord) -> Result<(), StoreError> {
    connection.execute(
        "INSERT INTO rust_launches(pid, router_pid) VALUES(?1, ?2) ON CONFLICT(pid) DO UPDATE SET router_pid = excluded.router_pid",
        params![launch.pid.to_i64(), launch.router.to_i64()],
    )?;
    Ok(())
}

pub fn forget_launch(connection: &Connection, launch: LaunchRecord) -> Result<(), StoreError> {
    connection.execute("DELETE FROM rust_launches WHERE pid = ?1 AND router_pid = ?2", params![launch.pid.to_i64(), launch.router.to_i64()])?;
    Ok(())
}

pub fn launches(connection: &Connection) -> Result<Vec<LaunchRecord>, StoreError> {
    let mut statement = connection.prepare_cached("SELECT pid, router_pid FROM rust_launches")?;
    let pairs = statement.query_map([], |row| Ok((row.get::<_, i64>(0)?, row.get::<_, i64>(1)?)))?.collect::<rusqlite::Result<Vec<_>>>()?;
    Ok(pairs.into_iter().filter_map(|(pid, router)| Some(LaunchRecord { pid: Pid::from_i64(pid).ok()?, router: Pid::from_i64(router).ok()? })).collect())
}
