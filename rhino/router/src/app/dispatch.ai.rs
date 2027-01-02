use std::sync::Arc;
use std::time::Duration;

use serde_json::Value;

use crate::app::diagnose::{self, CallContext};
use crate::app::slots::{SlotManager, Target};
use crate::cancel::CancelToken;
use crate::domain::arguments::{self, SLOT, SplitError, VERSION};
use crate::domain::envelope::{AutoSpawned, Payload, PluginSplit, ReturnResult, ToolError, ToolResult};
use crate::domain::errors::{ArgumentError, CallError, Recovery, SpawnContext, SpawnFailure};
use crate::domain::plugin::PluginCallError;
use crate::domain::slot::Slot;
use crate::domain::tool::{PluginTool, RouterTool, Tool};
use crate::infra::crash::CrashFinder;
use crate::infra::rhino::RhinoClient;

#[derive(Debug)]
pub struct DispatcherParts {
    pub slots: Arc<SlotManager>,
    pub client: RhinoClient,
    pub crash: CrashFinder,
    pub tool_timeout: Duration,
}

#[derive(Debug)]
pub struct Dispatcher {
    slots: Arc<SlotManager>,
    client: RhinoClient,
    crash: CrashFinder,
    tool_timeout: Duration,
}

impl Dispatcher {
    pub fn new(parts: DispatcherParts) -> Dispatcher {
        let DispatcherParts { slots, client, crash, tool_timeout } = parts;
        Dispatcher { slots, client, crash, tool_timeout }
    }

    pub fn call(&self, tool: Tool, arguments: Option<Value>, cancel: &CancelToken) -> Option<ToolResult> {
        match tool {
            Tool::Router(RouterTool::ListSlots) => Some(envelope(self.list_slots(cancel))),
            Tool::Router(RouterTool::SpawnSlot) => Some(envelope(self.spawn_slot(arguments.as_ref(), cancel))),
            Tool::Router(RouterTool::CloseSlot) => Some(envelope(self.close_slot(arguments.as_ref(), cancel))),
            Tool::Plugin(tool) => self.call_plugin(tool, arguments, cancel),
        }
    }

    fn list_slots(&self, cancel: &CancelToken) -> Result<Payload, ToolError> {
        let slots = self.slots.list(cancel).map_err(|error| error.to_tool_error())?;
        Ok(Payload::slots(&slots))
    }

    fn spawn_slot(&self, arguments: Option<&Value>, cancel: &CancelToken) -> Result<Payload, ToolError> {
        let version = argument(arguments, VERSION).and_then(arguments::spawn_slot_version).map_err(|error| error.to_tool_error())?;
        let slot = self.slots.spawn(version, cancel).map_err(|error| SpawnFailure { error, context: SpawnContext::SpawnSlot }.to_tool_error())?;
        Ok(Payload::slot(&slot))
    }

    fn close_slot(&self, arguments: Option<&Value>, cancel: &CancelToken) -> Result<Payload, ToolError> {
        let slot = argument(arguments, SLOT).and_then(arguments::close_slot_target).map_err(|error| error.to_tool_error())?;
        self.slots.close(&slot, cancel).map_err(|error| error.to_tool_error())?;
        Ok(Payload::closed())
    }

    fn call_plugin(&self, tool: PluginTool, arguments: Option<Value>, cancel: &CancelToken) -> Option<ToolResult> {
        let (slot, forwarded) = match arguments::split_slot(arguments) {
            Ok(split) => split,
            Err(error) => return Some(failure(&self.split_error(error, cancel), None)),
        };
        let Target { slot, recovery, auto_spawned } = match self.slots.target(tool, slot, cancel) {
            Ok(target) => target,
            Err(error) => return Some(failure(&error, None)),
        };
        if cancel.is_cancelled() {
            return None;
        }
        match self.client.call_tool(slot.listener.port, tool, forwarded, self.tool_timeout) {
            Ok(result) => {
                let split = PluginSplit::from_result(result);
                let envelope = ReturnResult { outcome: split.outcome, auto_spawned };
                Some(ToolResult::proxied(envelope, split.rest, split.is_error, split.structured_content))
            }
            // Shutdown stops the Rhino under a call in flight, so its failure says nothing about that Rhino and gets no reply.
            Err(_) if cancel.is_cancelled() => None,
            Err(error) => {
                let error = self.call_error(tool, &slot, recovery, error, cancel);
                log_info!("{tool} on slot '{}' failed: {}", slot.id, error.code());
                Some(failure(&error, auto_spawned))
            }
        }
    }

    fn split_error(&self, error: SplitError, cancel: &CancelToken) -> CallError {
        match error {
            SplitError::NotAnObject(got) => CallError::Arguments(ArgumentError::NotAnObject { got }),
            SplitError::SlotNotAString(got) => match self.slots.list(cancel) {
                Ok(slots) => CallError::InvalidSlot { got, live: slots.into_iter().map(|slot| slot.id).collect() },
                Err(error) => CallError::Store(error),
            },
        }
    }

    fn call_error(&self, tool: PluginTool, slot: &Slot, recovery: Recovery, error: PluginCallError, cancel: &CancelToken) -> CallError {
        match error {
            PluginCallError::Connection { detail } => {
                let facts = self.slots.settle_failure(slot, cancel);
                diagnose::connection_failure(&CallContext { slot, tool, recovery }, &detail, &facts, &self.crash, cancel)
            }
            PluginCallError::Timeout { after } => CallError::Timeout { tool, slot: slot.id.clone(), after },
            PluginCallError::Status { status, body } => CallError::HttpStatus { port: slot.listener.port, status, body },
            PluginCallError::TooLarge { limit } => CallError::TooLarge { tool, slot: slot.id.clone(), limit },
            PluginCallError::Reply(problem) => CallError::Reply { slot: slot.id.clone(), tool, problem },
        }
    }
}

fn argument<'a>(arguments: Option<&'a Value>, name: &str) -> Result<Option<&'a Value>, ArgumentError> {
    Ok(arguments::object(arguments)?.and_then(|arguments| arguments.get(name)))
}

fn envelope(result: Result<Payload, ToolError>) -> ToolResult {
    ToolResult::envelope(match result {
        Ok(payload) => ReturnResult::payload(payload),
        Err(error) => ReturnResult::error(error),
    })
}

fn failure(error: &CallError, auto_spawned: Option<AutoSpawned>) -> ToolResult {
    ToolResult::envelope(ReturnResult::error(error.to_tool_error()).with_auto_spawned(auto_spawned))
}
