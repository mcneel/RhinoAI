use serde::Deserialize;
use serde_json::Value;

use super::error::{Context, RigError, RigResult};

#[derive(Clone, PartialEq, Eq, Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SlotView {
    pub slot_id: String,
    pub port: u16,
    pub pid: u32,
    pub version: String,
    pub adopted: bool,
    pub endpoint: String,
}

#[derive(Clone, PartialEq, Debug, Deserialize)]
pub struct Echo {
    pub tool: String,
    pub arguments: Value,
    pub pid: u32,
    pub port: u16,
}

#[derive(Clone, PartialEq, Debug)]
pub struct ToolReply {
    result: Value,
}

impl ToolReply {
    pub fn from_response(response: &Value) -> RigResult<ToolReply> {
        match (response.get("result"), response.get("error")) {
            (Some(result), None) => Ok(ToolReply { result: result.clone() }),
            _ => Err(RigError::new(format!("tools/call did not return a result: {response}"))),
        }
    }

    pub fn result(&self) -> &Value {
        &self.result
    }

    pub fn is_error(&self) -> bool {
        self.result.get("isError").and_then(Value::as_bool).unwrap_or(false)
    }

    pub fn blocks(&self) -> &[Value] {
        self.result.get("content").and_then(Value::as_array).map_or(&[], Vec::as_slice)
    }

    pub fn envelope(&self) -> RigResult<Value> {
        let text = self
            .blocks()
            .first()
            .and_then(|block| block.get("text"))
            .and_then(Value::as_str)
            .context(format!("content[0] is not a text block: {}", self.result))?;
        let envelope: Value = serde_json::from_str(text).context(format!("content[0] is not a ReturnResult: {text}"))?;
        if envelope.is_object() { Ok(envelope) } else { Err(RigError::new(format!("content[0] is not a ReturnResult object: {text}"))) }
    }

    pub fn code(&self) -> Option<String> {
        self.envelope().ok()?.get("error")?.get("code")?.as_str().map(str::to_owned)
    }

    pub fn message(&self) -> Option<String> {
        self.envelope().ok()?.get("error")?.get("message")?.as_str().map(str::to_owned)
    }

    pub fn crash_report_path(&self) -> Option<String> {
        self.envelope().ok()?.get("error")?.get("crashReportPath")?.as_str().map(str::to_owned)
    }

    pub fn payload(&self) -> Option<Value> {
        self.envelope().ok()?.get("payload").cloned()
    }

    pub fn auto_spawned(&self) -> Option<Value> {
        self.envelope().ok()?.get("autoSpawnedSlot").cloned()
    }

    pub fn slot(&self) -> RigResult<SlotView> {
        let payload = self.payload().context(format!("no slot payload in {}", self.result))?;
        serde_json::from_value(payload).context("slot payload")
    }

    pub fn slots(&self) -> RigResult<Vec<SlotView>> {
        let payload = self.payload().context(format!("no slot list payload in {}", self.result))?;
        serde_json::from_value(payload).context("slot list payload")
    }

    pub fn echo(&self) -> RigResult<Echo> {
        let payload = self.payload().context(format!("no payload in {}", self.result))?;
        serde_json::from_value(payload.clone()).context(format!("not a fake Rhino echo: {payload}"))
    }
}
