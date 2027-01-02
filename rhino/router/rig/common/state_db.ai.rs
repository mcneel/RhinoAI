use std::time::Duration;

use rhino_mcp_router::infra::store::schema::{ANIMALS, SHARED_DDL};
use rusqlite::types::Value as Cell;
use rusqlite::{Connection, OptionalExtension, params};

use super::error::RigResult;
use super::home::Home;

pub const CSHARP_STAMP: &str = "0.4.0.0";

#[derive(Clone, PartialEq, Debug)]
pub struct Row {
    pub slot_id: Cell,
    pub version: Cell,
    pub port: Cell,
    pub pid: Cell,
    pub status: Cell,
    pub adopted: Cell,
    pub started_at: Cell,
    pub router_pid: Cell,
}

fn text(cell: &Cell) -> Option<&str> {
    match cell {
        Cell::Text(text) => Some(text),
        _ => None,
    }
}

fn integer(cell: &Cell) -> Option<i64> {
    match cell {
        Cell::Integer(value) => Some(*value),
        _ => None,
    }
}

impl Row {
    pub fn slot_id(&self) -> Option<&str> {
        text(&self.slot_id)
    }

    pub fn pid(&self) -> Option<i64> {
        integer(&self.pid)
    }

    pub fn port(&self) -> Option<i64> {
        integer(&self.port)
    }

    pub fn router_pid(&self) -> Option<i64> {
        integer(&self.router_pid)
    }

    pub fn adopted(&self) -> bool {
        integer(&self.adopted) == Some(1)
    }

    pub fn is_ready(&self) -> bool {
        text(&self.status).is_some_and(|status| status.eq_ignore_ascii_case("ready"))
    }

    pub fn is_launching(&self) -> bool {
        text(&self.status).is_some_and(|status| status.eq_ignore_ascii_case("launching"))
    }

    pub fn listener(&self) -> Option<(u32, u16)> {
        let pid = u32::try_from(self.pid()?).ok()?;
        let port = u16::try_from(self.port()?).ok()?;
        Some((pid, port))
    }
}

pub fn open(home: &Home) -> RigResult<Connection> {
    let connection = Connection::open(home.state_db())?;
    connection.busy_timeout(Duration::from_secs(5))?;
    Ok(connection)
}

pub struct WriteLock {
    connection: Connection,
}

pub fn hold_write_lock(home: &Home) -> RigResult<WriteLock> {
    let connection = open(home)?;
    connection.execute_batch("BEGIN IMMEDIATE")?;
    Ok(WriteLock { connection })
}

fn has_table(connection: &Connection, table: &str) -> RigResult<bool> {
    let found: Option<String> =
        connection.query_row("SELECT name FROM sqlite_master WHERE type = 'table' AND name = ?1", params![table], |row| row.get(0)).optional()?;
    Ok(found.is_some())
}

pub fn rows(home: &Home) -> RigResult<Vec<Row>> {
    if !home.state_db().exists() {
        return Ok(Vec::new());
    }
    let connection = open(home)?;
    if !has_table(&connection, "slots")? {
        return Ok(Vec::new());
    }
    let mut statement = connection.prepare("SELECT slot_id, version, port, pid, status, adopted, started_at, router_pid FROM slots ORDER BY rowid")?;
    let rows = statement
        .query_map([], |row| {
            Ok(Row {
                slot_id: row.get(0)?,
                version: row.get(1)?,
                port: row.get(2)?,
                pid: row.get(3)?,
                status: row.get(4)?,
                adopted: row.get(5)?,
                started_at: row.get(6)?,
                router_pid: row.get(7)?,
            })
        })?
        .collect::<Result<Vec<Row>, rusqlite::Error>>()?;
    Ok(rows)
}

pub fn meta(home: &Home) -> RigResult<Vec<(String, String)>> {
    if !home.state_db().exists() {
        return Ok(Vec::new());
    }
    let connection = open(home)?;
    if !has_table(&connection, "meta")? {
        return Ok(Vec::new());
    }
    let mut statement = connection.prepare("SELECT key, value FROM meta ORDER BY key")?;
    let entries = statement.query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?.collect::<Result<Vec<(String, String)>, rusqlite::Error>>()?;
    Ok(entries)
}

pub fn create_shared_schema(home: &Home) -> RigResult<()> {
    let connection = open(home)?;
    connection.execute_batch(SHARED_DDL)?;
    for (index, name) in (0_i64..).zip(ANIMALS) {
        connection.execute("INSERT OR IGNORE INTO name_pool(idx, name) VALUES (?1, ?2)", params![index, name])?;
    }
    Ok(())
}

pub fn stamp_like_csharp(home: &Home) -> RigResult<()> {
    create_shared_schema(home)?;
    open(home)?.execute("INSERT OR REPLACE INTO meta(key, value) VALUES ('router_version', ?1)", params![CSHARP_STAMP])?;
    Ok(())
}

pub fn wipe_like_csharp(home: &Home) -> RigResult<()> {
    open(home)?.execute_batch("CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL); DROP TABLE IF EXISTS slots; DELETE FROM meta;")?;
    stamp_like_csharp(home)
}

pub fn insert(home: &Home, row: &Row) -> RigResult<()> {
    create_shared_schema(home)?;
    open(home)?.execute(
        "INSERT INTO slots(slot_id, version, port, pid, status, adopted, started_at, router_pid) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)",
        params![row.slot_id, row.version, row.port, row.pid, row.status, row.adopted, row.started_at, row.router_pid],
    )?;
    Ok(())
}

pub fn backdate_launching(home: &Home, by: Duration) -> RigResult<usize> {
    let millis = i64::try_from(by.as_millis()).unwrap_or(i64::MAX);
    Ok(open(home)?.execute("UPDATE slots SET started_at = started_at - ?1 WHERE status = 'launching'", params![millis])?)
}

pub fn launching_port(home: &Home) -> RigResult<Option<u16>> {
    Ok(rows(home)?.iter().filter(|row| row.is_launching()).find_map(|row| row.port().and_then(|port| u16::try_from(port).ok())))
}

pub fn user_version(home: &Home) -> RigResult<i64> {
    Ok(open(home)?.query_row("PRAGMA user_version", [], |row| row.get(0))?)
}
