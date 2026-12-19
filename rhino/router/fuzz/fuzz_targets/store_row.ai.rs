#![no_main]

use libfuzzer_sys::fuzz_target;
use rhino_mcp_router::domain::row::{RawRow, RowState, SlotRow, SqlValue};

fn cell(bytes: &[u8]) -> SqlValue {
    let Some((tag, rest)) = bytes.split_first() else {
        return SqlValue::Null;
    };
    let mut word = [0_u8; 8];
    for (slot, byte) in word.iter_mut().zip(rest) {
        *slot = *byte;
    }
    match tag % 5 {
        0 => SqlValue::Null,
        1 => SqlValue::Integer(i64::from_le_bytes(word)),
        2 => SqlValue::Real(f64::from_le_bytes(word)),
        3 => SqlValue::Text(String::from_utf8_lossy(rest).into_owned()),
        _ => SqlValue::Blob(rest.to_vec()),
    }
}

fuzz_target!(|data: &[u8]| {
    let mut cells = data.split(|byte| *byte == 0xff).map(cell);
    let mut next = || cells.next().unwrap_or(SqlValue::Null);
    let raw = RawRow { slot_id: next(), version: next(), port: next(), pid: next(), status: next(), adopted: next(), started_at: next(), router_pid: next() };
    if let Ok(row) = SlotRow::decode(&raw) {
        assert_eq!(row.ready().is_some(), matches!(row.state, RowState::Ready(_)));
    }
});
