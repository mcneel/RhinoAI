use std::fmt::Write as _;
use std::io::{self, BufRead, BufReader, ErrorKind, Read, Write};
use std::net::TcpStream;

const MAX_HEAD: usize = 64 * 1024;
const MAX_BODY: u64 = 64 * 1024 * 1024;

#[derive(Clone, Debug)]
pub struct Request {
    pub method: String,
    pub path: String,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

fn malformed(what: &str) -> io::Error {
    io::Error::new(ErrorKind::InvalidData, what.to_owned())
}

impl Request {
    pub fn read(stream: &TcpStream) -> io::Result<Request> {
        let mut reader = BufReader::new(stream);
        let mut lines = Vec::new();
        let mut size = 0;
        loop {
            let mut line = String::new();
            let read = reader.read_line(&mut line)?;
            size += read;
            if read == 0 {
                return Err(io::Error::new(ErrorKind::UnexpectedEof, "the connection closed inside the request head"));
            }
            if size > MAX_HEAD {
                return Err(malformed("request head too large"));
            }
            let line = line.trim_end_matches(['\r', '\n']).to_owned();
            if line.is_empty() {
                break;
            }
            lines.push(line);
        }
        let mut lines = lines.into_iter();
        let request_line = lines.next().ok_or_else(|| malformed("no request line"))?;
        let mut parts = request_line.split(' ');
        let (Some(method), Some(path)) = (parts.next(), parts.next()) else {
            return Err(malformed("bad request line"));
        };
        let headers: Vec<(String, String)> =
            lines.filter_map(|line| line.split_once(':').map(|(name, value)| (name.trim().to_owned(), value.trim().to_owned()))).collect();
        let mut request = Request { method: method.to_owned(), path: path.to_owned(), headers, body: Vec::new() };
        let length = match request.header("content-length") {
            Some(length) => length.parse::<u64>().map_err(|_| malformed("bad Content-Length"))?,
            None => 0,
        };
        if length > MAX_BODY {
            return Err(malformed("request body too large"));
        }
        reader.take(length).read_to_end(&mut request.body)?;
        if u64::try_from(request.body.len()).ok() != Some(length) {
            return Err(io::Error::new(ErrorKind::UnexpectedEof, "the connection closed inside the request body"));
        }
        Ok(request)
    }

    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(key, _)| key.eq_ignore_ascii_case(name)).map(|(_, value)| value.as_str())
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Response {
    status: u16,
    content_type: Option<&'static str>,
    body: Vec<u8>,
}

impl Response {
    pub fn new(status: u16, content_type: Option<&'static str>, body: impl Into<Vec<u8>>) -> Response {
        Response { status, content_type, body: body.into() }
    }

    pub fn json(body: &serde_json::Value) -> Response {
        Response::new(200, Some("application/json; charset=utf-8"), body.to_string())
    }

    pub fn empty(status: u16) -> Response {
        Response::new(status, None, Vec::new())
    }

    pub fn write_to(&self, mut stream: &TcpStream) -> io::Result<()> {
        let mut head = format!("HTTP/1.1 {} {}\r\n", self.status, reason(self.status));
        if let Some(content_type) = self.content_type {
            let _ = write!(head, "Content-Type: {content_type}\r\n");
        }
        let _ = write!(head, "Content-Length: {}\r\nConnection: close\r\n\r\n", self.body.len());
        stream.write_all(head.as_bytes())?;
        stream.write_all(&self.body)?;
        stream.flush()
    }
}

fn reason(status: u16) -> &'static str {
    match status {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status",
    }
}
