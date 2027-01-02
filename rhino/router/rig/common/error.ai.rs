use std::fmt;

#[derive(Debug)]
pub struct RigError(String);

pub type RigResult<T> = Result<T, RigError>;

impl RigError {
    pub fn new(message: impl Into<String>) -> RigError {
        RigError(message.into())
    }
}

impl fmt::Display for RigError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for RigError {}

impl From<std::io::Error> for RigError {
    fn from(error: std::io::Error) -> RigError {
        RigError(error.to_string())
    }
}

impl From<serde_json::Error> for RigError {
    fn from(error: serde_json::Error) -> RigError {
        RigError(format!("JSON: {error}"))
    }
}

impl From<rusqlite::Error> for RigError {
    fn from(error: rusqlite::Error) -> RigError {
        RigError(format!("state.db: {error}"))
    }
}

pub trait Context<T> {
    fn context(self, what: impl fmt::Display) -> RigResult<T>;
}

impl<T, E: fmt::Display> Context<T> for Result<T, E> {
    fn context(self, what: impl fmt::Display) -> RigResult<T> {
        self.map_err(|error| RigError(format!("{what}: {error}")))
    }
}

impl<T> Context<T> for Option<T> {
    fn context(self, what: impl fmt::Display) -> RigResult<T> {
        self.ok_or_else(|| RigError(what.to_string()))
    }
}
