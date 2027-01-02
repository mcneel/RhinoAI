use rusqlite::types::ValueRef;
use rusqlite::{Connection, Row, params};

use crate::domain::errors::StoreError;
use crate::domain::ids::Port;
use crate::domain::row::{RawRow, RowProblem, SlotRow, SqlValue};

const ALL_ROWS: &str = "SELECT slot_id, version, port, pid, status, adopted, started_at, router_pid FROM slots ORDER BY started_at, rowid";

pub fn sql_value(value: ValueRef<'_>) -> SqlValue {
    match value {
        ValueRef::Null => SqlValue::Null,
        ValueRef::Integer(integer) => SqlValue::Integer(integer),
        ValueRef::Real(real) => SqlValue::Real(real),
        ValueRef::Text(text) => match std::str::from_utf8(text) {
            Ok(text) => SqlValue::Text(text.to_owned()),
            Err(_) => SqlValue::Blob(text.to_vec()),
        },
        ValueRef::Blob(blob) => SqlValue::Blob(blob.to_vec()),
    }
}

pub fn raw_row(row: &Row<'_>) -> rusqlite::Result<RawRow> {
    let column = |name: &str| row.get_ref(name).map(sql_value);
    Ok(RawRow {
        slot_id: column("slot_id")?,
        version: column("version")?,
        port: column("port")?,
        pid: column("pid")?,
        status: column("status")?,
        adopted: column("adopted")?,
        started_at: column("started_at")?,
        router_pid: column("router_pid")?,
    })
}

pub fn all(connection: &Connection) -> Result<Vec<Result<SlotRow, RowProblem>>, StoreError> {
    let mut statement = connection.prepare_cached(ALL_ROWS)?;
    let raw = statement.query_map([], raw_row)?.collect::<rusqlite::Result<Vec<RawRow>>>()?;
    Ok(raw.iter().map(SlotRow::decode).collect())
}

pub fn ports(connection: &Connection) -> Result<Vec<Port>, StoreError> {
    let mut statement = connection.prepare("SELECT port FROM slots WHERE port IS NOT NULL")?;
    let raw = statement.query_map([], |row| row.get_ref(0).map(sql_value))?.collect::<rusqlite::Result<Vec<SqlValue>>>()?;
    Ok(raw
        .into_iter()
        .filter_map(|value| match value {
            SqlValue::Integer(port) => Port::from_i64(port).ok(),
            SqlValue::Null | SqlValue::Real(_) | SqlValue::Text(_) | SqlValue::Blob(_) => None,
        })
        .collect())
}

pub fn port_taken(connection: &Connection, port: Port) -> Result<bool, StoreError> {
    Ok(connection.query_row("SELECT EXISTS(SELECT 1 FROM slots WHERE port = ?1)", params![port.to_i64()], |row| row.get(0))?)
}

pub fn launch_unidentified(connection: &Connection) -> Result<bool, StoreError> {
    Ok(connection
        .prepare_cached(
            "SELECT EXISTS(SELECT 1 FROM slots WHERE status = 'launching' COLLATE NOCASE AND pid IS NULL AND port IS NOT NULL AND router_pid IN (SELECT pid FROM rust_routers))",
        )?
        .query_row([], |row| row.get(0))?)
}
