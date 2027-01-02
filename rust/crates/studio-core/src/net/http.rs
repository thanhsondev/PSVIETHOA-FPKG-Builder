//! HTTP/1.1 tối thiểu để nói chuyện với payload trên PS5: mỗi yêu cầu một kết nối, không TLS, huỷ được giữa chừng.

use std::{fmt::Write as _, time::Duration};

use super::Link;
use crate::{Error, Result, job::CancelToken};

const CONNECT: Duration = Duration::from_secs(5);
const CHUNK: usize = 1 << 20;
const MAX_HEAD: usize = 64 << 10;
/// Chữ báo lỗi của máy chủ chỉ lấy chừng này.
const MAX_ERROR: usize = 300;

pub(crate) struct Client<'a> {
    pub host: &'a str,
    pub port: u16,
    pub cancel: &'a CancelToken,
}

impl Client<'_> {
    /// `idle`: im lặng quá chừng này thì coi như hỏng (máy chủ có thể nghĩ lâu trước khi trả lời).
    pub(crate) fn get(&self, target: &str, idle: Duration) -> Result<Vec<u8>> {
        self.send("GET", target, None, idle, &|_| {})
    }

    pub(crate) fn post(&self, target: &str, body: &[u8], idle: Duration, sent: &dyn Fn(usize)) -> Result<Vec<u8>> {
        self.send("POST", target, Some(body), idle, sent)
    }

    fn send(&self, method: &str, target: &str, body: Option<&[u8]>, idle: Duration, sent: &dyn Fn(usize)) -> Result<Vec<u8>> {
        let mut link = Link::connect(self.host, self.port, CONNECT.min(idle), self.cancel)?;
        let mut head = format!("{method} {target} HTTP/1.1\r\nHost: {}:{}\r\nConnection: close\r\n", self.host, self.port);
        if let Some(body) = body {
            // Ghi vào String không bao giờ lỗi.
            let _ = write!(head, "Content-Type: application/octet-stream\r\nContent-Length: {}\r\n", body.len());
        }
        link.write_all((head + "\r\n").as_bytes(), idle)?;
        let mut done = 0;
        for chunk in body.unwrap_or_default().chunks(CHUNK) {
            link.write_all(chunk, idle)?;
            done += chunk.len();
            sent(done);
        }
        let mut raw = Vec::new();
        let head_end = loop {
            if let Some(at) = raw.windows(4).position(|w| w == b"\r\n\r\n") {
                break at + 4;
            }
            if raw.len() > MAX_HEAD || !more(&mut link, &mut raw, idle)? {
                return Err(self.broken());
            }
        };
        let head = String::from_utf8_lossy(&raw[..head_end]).into_owned();
        let status: u16 = head.split(' ').nth(1).and_then(|s| s.parse().ok()).ok_or_else(|| self.broken())?;
        let header = |name: &str| head.lines().skip(1).filter_map(|l| l.split_once(':')).find(|(n, _)| n.eq_ignore_ascii_case(name)).map(|(_, v)| v.trim());
        let length = header("Content-Length").map(|v| v.parse::<usize>().map_err(|_| self.broken())).transpose()?;
        let chunked = header("Transfer-Encoding").is_some_and(|v| v.eq_ignore_ascii_case("chunked"));
        let mut body = raw.split_off(head_end);
        while (chunked || length.is_none_or(|n| body.len() < n)) && more(&mut link, &mut body, idle)? {}
        if chunked {
            body = unchunk(&body).ok_or_else(|| self.broken())?;
        } else if let Some(n) = length {
            if body.len() < n {
                return Err(self.broken());
            }
            body.truncate(n);
        }
        if status == 200 {
            return Ok(body);
        }
        let text = String::from_utf8_lossy(&body[..body.len().min(MAX_ERROR)]).trim().to_owned();
        Err(Error::invalid(if text.is_empty() { format!("{}:{} trả về HTTP {status}", self.host, self.port) } else { text }))
    }

    fn broken(&self) -> Error {
        Error::corrupt(format!("{}:{} cắt kết nối giữa chừng hoặc trả lời sai dạng.", self.host, self.port))
    }
}

fn more(link: &mut Link, into: &mut Vec<u8>, idle: Duration) -> Result<bool> {
    let at = into.len();
    into.resize(at + (64 << 10), 0);
    let read = link.read(&mut into[at..], idle, || {});
    into.truncate(at + *read.as_ref().unwrap_or(&0));
    Ok(read? > 0)
}

fn unchunk(mut raw: &[u8]) -> Option<Vec<u8>> {
    let mut out = Vec::new();
    loop {
        let end = raw.windows(2).position(|w| w == b"\r\n")?;
        let size = usize::from_str_radix(std::str::from_utf8(&raw[..end]).ok()?.split(';').next()?.trim(), 16).ok()?;
        raw = &raw[end + 2..];
        if size == 0 {
            return Some(out);
        }
        out.extend_from_slice(raw.get(..size)?);
        raw = raw.get(size..)?.strip_prefix(b"\r\n")?;
    }
}

/// Tham số trong địa chỉ: mã hoá mọi thứ trừ chữ, số và `-_.~`.
pub(crate) fn escape(value: &str) -> String {
    value.bytes().fold(String::new(), |mut s, b| {
        if b.is_ascii_alphanumeric() || b"-_.~".contains(&b) {
            s.push(char::from(b));
        } else {
            let _ = write!(s, "%{b:02X}");
        }
        s
    })
}

#[cfg(test)]
mod tests {
    use std::{
        io::{Read as _, Write as _},
        net::TcpListener,
        thread,
    };

    use super::*;

    /// Trả lời một yêu cầu bằng đúng `reply`.
    fn once(reply: &'static [u8]) -> u16 {
        let listener = TcpListener::bind("127.0.0.1:0").expect("cổng");
        let port = listener.local_addr().expect("cổng").port();
        thread::spawn(move || {
            let (mut stream, _) = listener.accept().expect("nối");
            let _ = stream.read(&mut [0; 4096]);
            let _ = stream.write_all(reply);
        });
        port
    }

    fn get(reply: &'static [u8]) -> Result<Vec<u8>> {
        let cancel = CancelToken::new();
        Client { host: "127.0.0.1", port: once(reply), cancel: &cancel }.get("/x", Duration::from_secs(5))
    }

    #[test]
    fn bodies_arrive_by_length_by_chunks_or_until_close() {
        assert_eq!(get(b"HTTP/1.1 200 OK\r\ncontent-length: 3\r\n\r\nabc").expect("đủ"), b"abc");
        assert_eq!(get(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nab\r\n1;x=y\r\nc\r\n0\r\n\r\n").expect("đủ"), b"abc");
        assert_eq!(get(b"HTTP/1.0 200 OK\r\n\r\nabc").expect("đủ"), b"abc");
    }

    #[test]
    fn short_or_failed_replies_are_errors() {
        assert!(get(b"HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nabc").is_err());
        assert!(get(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nab").is_err());
        assert!(get(b"").is_err());
        assert_eq!(get(b"HTTP/1.1 500 Loi\r\nContent-Length: 4\r\n\r\nbusy").expect_err("lỗi").to_string(), "busy");
    }

    #[test]
    fn query_values_are_escaped() {
        assert_eq!(escape("sce_sys/a b.sfo"), "sce_sys%2Fa%20b.sfo");
        assert_eq!(escape("é"), "%C3%A9");
    }
}
