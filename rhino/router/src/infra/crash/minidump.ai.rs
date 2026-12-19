use crate::domain::crash::{CrashFacts, CrashFormat, CrashParseError};
use crate::domain::ids::{Pid, UnixMillis};

const SIGNATURE: u32 = u32::from_le_bytes(*b"MDMP");
const VERSION: u32 = 0xA793;
const HEADER_BYTES: usize = 32;
const DIRECTORY_ENTRY_BYTES: usize = 12;
const MISC_INFO_STREAM: u32 = 15;
const MISC_INFO_BYTES: usize = 24;
const MISC1_PROCESS_ID: u32 = 0x1;

#[derive(Clone, Copy)]
struct Stream {
    kind: u32,
    size: u32,
    rva: u32,
}

impl Stream {
    fn decode(&[k0, k1, k2, k3, s0, s1, s2, s3, r0, r1, r2, r3]: &[u8; DIRECTORY_ENTRY_BYTES]) -> Stream {
        Stream { kind: u32::from_le_bytes([k0, k1, k2, k3]), size: u32::from_le_bytes([s0, s1, s2, s3]), rva: u32::from_le_bytes([r0, r1, r2, r3]) }
    }
}

pub fn parse(bytes: &[u8]) -> Result<CrashFacts, CrashParseError> {
    let header = bytes.get(..HEADER_BYTES).ok_or_else(|| problem("shorter than the 32-byte header"))?;
    let field = |offset| u32_le(header, offset).ok_or_else(|| problem("shorter than the 32-byte header"));
    if field(0)? != SIGNATURE {
        return Err(problem("no MDMP signature"));
    }
    if (field(4)? & 0xFFFF) != VERSION {
        return Err(problem("not minidump format version 0xA793"));
    }
    let pid = match misc_info_stream(bytes, field(8)?, field(12)?)? {
        Some(stream) => process_id(bytes, stream)?,
        None => None,
    };
    let time_date_stamp = field(20)?;
    let captured_at = (time_date_stamp != 0).then(|| UnixMillis::from_raw(i64::from(time_date_stamp) * 1_000));
    Ok(CrashFacts { pid, captured_at })
}

fn misc_info_stream(bytes: &[u8], count: u32, rva: u32) -> Result<Option<Stream>, CrashParseError> {
    let length = usize::try_from(count).ok().and_then(|count| count.checked_mul(DIRECTORY_ENTRY_BYTES));
    let directory = length.and_then(|length| span(bytes, rva, length)).ok_or_else(|| problem("the stream directory runs past the end of the data"))?;
    let mut streams = directory.as_chunks::<DIRECTORY_ENTRY_BYTES>().0.iter().map(Stream::decode).filter(|stream| stream.kind == MISC_INFO_STREAM);
    let first = streams.next();
    if streams.next().is_some() {
        return Err(problem("more than one MiscInfo stream"));
    }
    Ok(first)
}

fn process_id(bytes: &[u8], stream: Stream) -> Result<Option<Pid>, CrashParseError> {
    if usize::try_from(stream.size).is_ok_and(|size| size < MISC_INFO_BYTES) {
        return Err(problem("the MiscInfo stream is shorter than 24 bytes"));
    }
    let field = |offset| {
        span(bytes, stream.rva, MISC_INFO_BYTES)
            .and_then(|info| u32_le(info, offset))
            .ok_or_else(|| problem("the MiscInfo stream runs past the end of the data"))
    };
    let (flags, raw) = (field(4)?, field(8)?);
    Ok(if (flags & MISC1_PROCESS_ID) == 0 { None } else { Pid::new(raw).ok() })
}

fn span(bytes: &[u8], rva: u32, length: usize) -> Option<&[u8]> {
    let start = usize::try_from(rva).ok()?;
    bytes.get(start..start.checked_add(length)?)
}

fn u32_le(bytes: &[u8], offset: usize) -> Option<u32> {
    let chunk = bytes.get(offset..offset.checked_add(4)?)?;
    Some(u32::from_le_bytes(chunk.try_into().ok()?))
}

fn problem(detail: &str) -> CrashParseError {
    CrashParseError { format: CrashFormat::Minidump, detail: detail.to_owned() }
}
