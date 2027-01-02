use std::any::Any;
use std::panic::{self, AssertUnwindSafe};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::Instant;

use serde_json::Value;

use crate::app::dispatch::Dispatcher;
use crate::cancel::{CancelToken, Shutdown};
use crate::domain::envelope::{ErrorCode, ReturnResult, ToolError, ToolResult};
use crate::domain::text::{DETAIL_CHARS, excerpt};
use crate::domain::tool::Tool;
use crate::mcp::jsonrpc::{self, RequestId};
use crate::mcp::pool::CallPool;
use crate::mcp::writer::Writer;

const MAX_RUNNING: usize = 64;
const MAX_WAITING: usize = 256;

pub struct Calls {
    shared: Arc<Shared>,
    pool: CallPool,
}

struct Shared {
    dispatcher: Arc<Dispatcher>,
    writer: Writer,
    shutdown: Shutdown,
    in_flight: InFlight,
}

struct Call {
    id: RequestId,
    tool: Tool,
    arguments: Option<Value>,
    token: CancelToken,
    ticket: Ticket,
}

impl Calls {
    pub fn new(dispatcher: Arc<Dispatcher>, writer: Writer, shutdown: Shutdown) -> Calls {
        let shared = Shared { dispatcher, writer, shutdown, in_flight: InFlight::default() };
        Calls { shared: Arc::new(shared), pool: CallPool::new(MAX_RUNNING, MAX_WAITING) }
    }

    pub fn submit(&self, id: RequestId, tool: Tool, arguments: Option<Value>) {
        let token = self.shared.shutdown.token().child();
        let ticket = self.shared.in_flight.begin(id.clone(), token.clone());
        let call = Call { id: id.clone(), tool, arguments, token, ticket };
        let shared = Arc::clone(&self.shared);
        if let Err(full) = self.pool.submit(Box::new(move || shared.run(call))) {
            log_warn!("refused {tool} (request {id}): {full}");
            self.shared.in_flight.end(ticket);
            self.shared.reply(&id, busy());
        }
    }

    pub fn cancel(&self, id: &RequestId) {
        if !self.shared.in_flight.cancel(id) {
            log_debug!("nothing to cancel for request {id}");
        }
    }
}

impl Shared {
    fn run(&self, call: Call) {
        let Call { id, tool, arguments, token, ticket } = call;
        let started = Instant::now();
        let result = if token.is_cancelled() { None } else { self.dispatch(tool, arguments, &token) };
        self.in_flight.end(ticket);
        match result {
            Some(result) if !token.is_cancelled() => {
                let outcome = if result.is_error { "failed" } else { "succeeded" };
                log_debug!("{tool} (request {id}) {outcome} in {} ms", started.elapsed().as_millis());
                self.reply(&id, result);
            }
            Some(_) | None => log_debug!("{tool} (request {id}) was cancelled, so it gets no reply"),
        }
    }

    fn dispatch(&self, tool: Tool, arguments: Option<Value>, token: &CancelToken) -> Option<ToolResult> {
        panic::catch_unwind(AssertUnwindSafe(|| self.dispatcher.call(tool, arguments, token))).unwrap_or_else(|payload| {
            let detail = format!("{tool} panicked: {}", excerpt(panic_message(payload.as_ref()), DETAIL_CHARS));
            Some(ToolResult::envelope(ReturnResult::error(ToolError::unexpected(detail))))
        })
    }

    fn reply(&self, id: &RequestId, result: ToolResult) {
        self.writer.send(jsonrpc::result_line(id, &result.into_json()));
    }
}

fn busy() -> ToolResult {
    let message = format!("The router is already running {MAX_RUNNING} tool calls with {MAX_WAITING} more waiting. Retry once some have finished.");
    ToolResult::envelope(ReturnResult::error(ToolError::new(ErrorCode::RouterBusy, message)))
}

fn panic_message(payload: &(dyn Any + Send)) -> &str {
    match payload.downcast_ref::<&str>() {
        Some(message) => message,
        None => payload.downcast_ref::<String>().map_or("no message", String::as_str),
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
struct Ticket(u64);

#[derive(Default)]
struct InFlight {
    running: Mutex<Vec<Running>>,
    next_ticket: AtomicU64,
}

struct Running {
    ticket: Ticket,
    id: RequestId,
    token: CancelToken,
}

impl InFlight {
    fn begin(&self, id: RequestId, token: CancelToken) -> Ticket {
        let ticket = Ticket(self.next_ticket.fetch_add(1, Ordering::Relaxed));
        self.running().push(Running { ticket, id, token });
        ticket
    }

    fn end(&self, ticket: Ticket) {
        self.running().retain(|running| running.ticket != ticket);
    }

    fn cancel(&self, id: &RequestId) -> bool {
        let mut found = false;
        for running in self.running().iter().filter(|running| running.id == *id) {
            running.token.cancel();
            found = true;
        }
        found
    }

    fn running(&self) -> MutexGuard<'_, Vec<Running>> {
        self.running.lock().unwrap_or_else(PoisonError::into_inner)
    }
}
