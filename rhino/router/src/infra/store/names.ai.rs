use rusqlite::{Connection, OptionalExtension, params};

use super::schema::ANIMALS;
use crate::domain::errors::StoreError;
use crate::domain::ids::SlotId;

const POOL_SIZE: u64 = ANIMALS.len() as u64;

// A persisted cursor instead of first-fit, so a freed name is never handed to another listener.
pub fn allocate(connection: &Connection) -> Result<SlotId, StoreError> {
    let stored: Option<i64> = connection.query_row("SELECT next FROM rust_name_cursor WHERE id = 1", [], |row| row.get(0)).optional()?;
    let rows: i64 = connection.query_row("SELECT COUNT(*) FROM slots", [], |row| row.get(0))?;
    let mut position = stored.and_then(|next| u64::try_from(next).ok()).unwrap_or(0);
    for _ in 0..=rows {
        let name = name_at(position);
        position = position.saturating_add(1);
        if !taken(connection, &name)? {
            let next = i64::try_from(position).unwrap_or(i64::MAX);
            connection.execute("INSERT INTO rust_name_cursor(id, next) VALUES(1, ?1) ON CONFLICT(id) DO UPDATE SET next = excluded.next", params![next])?;
            return SlotId::parse(&name).map_err(|error| StoreError::Sql { detail: error.to_string() });
        }
    }
    Err(StoreError::Sql { detail: "every slot name the cursor offered is already in the slots table".to_owned() })
}

pub fn taken(connection: &Connection, name: &str) -> Result<bool, StoreError> {
    Ok(connection.prepare_cached("SELECT EXISTS(SELECT 1 FROM slots WHERE slot_id = ?1)")?.query_row(params![name], |row| row.get(0))?)
}

fn name_at(position: u64) -> String {
    let animal = usize::try_from(position % POOL_SIZE).ok().and_then(|index| ANIMALS.get(index)).copied().unwrap_or("slot");
    match position / POOL_SIZE {
        0 => animal.to_owned(),
        generation => format!("{animal}-{}", generation.saturating_add(1)),
    }
}
