use rusqlite::{Connection, Transaction, TransactionBehavior, params};

use crate::domain::errors::StoreError;

pub const ANIMALS: [&str; 50] = [
    "aardvark",
    "armadillo",
    "axolotl",
    "badger",
    "bonobo",
    "capybara",
    "caracal",
    "cheetah",
    "coati",
    "dingo",
    "dugong",
    "echidna",
    "falcon",
    "fennec",
    "ferret",
    "gecko",
    "gibbon",
    "hedgehog",
    "ibex",
    "jerboa",
    "kakapo",
    "kinkajou",
    "koala",
    "lemur",
    "llama",
    "macaw",
    "magpie",
    "manatee",
    "marmot",
    "meerkat",
    "mongoose",
    "narwhal",
    "numbat",
    "ocelot",
    "okapi",
    "otter",
    "panda",
    "pangolin",
    "pika",
    "platypus",
    "puffin",
    "quokka",
    "quoll",
    "raccoon",
    "serval",
    "sifaka",
    "tapir",
    "tarsier",
    "vicuna",
    "wombat",
];

pub const SHARED_DDL: &str = "CREATE TABLE IF NOT EXISTS meta (
  key   TEXT PRIMARY KEY,
  value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS slots (
  slot_id     TEXT PRIMARY KEY,
  version     TEXT NOT NULL,
  port        INTEGER,
  pid         INTEGER,
  status      TEXT NOT NULL,
  adopted     INTEGER NOT NULL,
  started_at  INTEGER NOT NULL,
  router_pid  INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS idx_slots_version_status ON slots(version, status);
CREATE INDEX IF NOT EXISTS idx_slots_pid            ON slots(pid);
CREATE TABLE IF NOT EXISTS name_pool (
  idx  INTEGER PRIMARY KEY,
  name TEXT UNIQUE NOT NULL);";

pub const RUST_DDL: &str = "CREATE TABLE IF NOT EXISTS rust_routers (
  pid    INTEGER PRIMARY KEY,
  start  INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS rust_launches (
  pid         INTEGER PRIMARY KEY,
  router_pid  INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS rust_name_cursor (
  id    INTEGER PRIMARY KEY CHECK (id = 1),
  next  INTEGER NOT NULL);";

// C# routers delete all of meta when its stamp differs, so the Rust schema version lives in user_version.
pub const RUST_SCHEMA_VERSION: i64 = 1;

pub fn ensure(connection: &Connection) -> Result<(), StoreError> {
    let transaction = Transaction::new_unchecked(connection, TransactionBehavior::Immediate)?;
    transaction.execute_batch(SHARED_DDL)?;
    {
        let mut seed = transaction.prepare("INSERT OR IGNORE INTO name_pool(idx, name) VALUES(?1, ?2)")?;
        for (index, name) in (0_i64..).zip(ANIMALS) {
            seed.execute(params![index, name])?;
        }
    }
    transaction.execute_batch(RUST_DDL)?;
    let version: i64 = transaction.pragma_query_value(None, "user_version", |row| row.get(0))?;
    if version < RUST_SCHEMA_VERSION {
        transaction.pragma_update(None, "user_version", RUST_SCHEMA_VERSION)?;
    }
    transaction.commit()?;
    Ok(())
}
