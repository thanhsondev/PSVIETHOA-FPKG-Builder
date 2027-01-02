//! HTTP phục vụ đúng một file .pkg cho PS5, có Range. PS5 mở nhiều kết nối và đọc các đoạn không theo thứ tự.

use std::{
    collections::VecDeque,
    fs::File,
    io::{self, BufRead as _, BufReader, Read as _, Write as _},
    net::{IpAddr, Ipv4Addr, Shutdown, TcpListener, TcpStream},
    ops::Range,
    path::Path,
    sync::{
        Arc, Mutex, MutexGuard, PoisonError,
        atomic::{AtomicBool, Ordering},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

use crate::{Error, Result, error::IoContext as _, fsutil::read_exact_at};

const BLOCK: usize = 1 << 20;
const MAX_HEADER: u64 = 64 << 10;
const KEPT_REQUESTS: usize = 40;
const SHOWN_REQUESTS: usize = 8;
const ACCEPT_POLL: Duration = Duration::from_millis(20);

pub(super) struct PackageServer {
    shared: Arc<Shared>,
    acceptor: Option<JoinHandle<()>>,
}

struct Shared {
    file: File,
    size: u64,
    url_path: String,
    stop: AtomicBool,
    state: Mutex<State>,
}

struct State {
    coverage: Coverage,
    requests: VecDeque<String>,
    last_activity: Instant,
    open: Vec<TcpStream>,
}

impl Shared {
    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl PackageServer {
    /// `pc_ip` là địa chỉ PS5 sẽ gọi tới. Chỉ gọi trong máy (test) thì chỉ nghe trong máy, để tường lửa Windows khỏi hỏi quyền.
    pub(super) fn start(path: &Path, url_path: String, pc_ip: &str, port: u16) -> Result<Self> {
        let file = File::open(path).at(path)?;
        let size = file.metadata().at(path)?.len();
        let local_only = pc_ip.parse::<IpAddr>().is_ok_and(|ip| ip == Ipv4Addr::LOCALHOST);
        let listener = TcpListener::bind((if local_only { Ipv4Addr::LOCALHOST } else { Ipv4Addr::UNSPECIFIED }, port))
            .and_then(|l| l.set_nonblocking(true).map(|()| l))
            .map_err(|e| Error::invalid(format!("Không mở được cổng {port} trên PC: {e} (đổi cổng HTTP khác).")))?;
        let state = State { coverage: Coverage::default(), requests: VecDeque::new(), last_activity: Instant::now(), open: Vec::new() };
        let shared = Arc::new(Shared { file, size, url_path, stop: AtomicBool::new(false), state: Mutex::new(state) });
        let for_thread = Arc::clone(&shared);
        let acceptor = thread::spawn(move || accept(&listener, &for_thread));
        Ok(Self { shared, acceptor: Some(acceptor) })
    }

    /// Số byte khác nhau PS5 đã đọc; đọc lại không tính hai lần.
    pub(super) fn covered(&self) -> u64 {
        self.shared.state().coverage.total()
    }

    pub(super) fn idle(&self) -> Duration {
        self.shared.state().last_activity.elapsed()
    }

    pub(super) fn recent_requests(&self) -> Vec<String> {
        let state = self.shared.state();
        state.requests.iter().skip(state.requests.len().saturating_sub(SHOWN_REQUESTS)).cloned().collect()
    }
}

impl Drop for PackageServer {
    fn drop(&mut self) {
        self.shared.stop.store(true, Ordering::Relaxed);
        if let Some(acceptor) = self.acceptor.take() {
            let _ = acceptor.join();
        }
        // Luồng đang gửi dở thoát ngay khi kết nối bị đóng.
        for stream in self.shared.state().open.drain(..) {
            let _ = stream.shutdown(Shutdown::Both);
        }
    }
}

fn accept(listener: &TcpListener, shared: &Arc<Shared>) {
    while !shared.stop.load(Ordering::Relaxed) {
        let Ok((stream, _)) = listener.accept() else {
            thread::sleep(ACCEPT_POLL);
            continue;
        };
        // Trên Windows kết nối mới thừa hưởng chế độ không chặn của cổng nghe.
        let Ok(kept) = stream.set_nonblocking(false).and_then(|()| stream.set_nodelay(true)).and_then(|()| stream.try_clone()) else { continue };
        shared.state().open.push(kept);
        let shared = Arc::clone(shared);
        thread::spawn(move || {
            // PS5 cắt kết nối giữa chừng là chuyện thường: nó sẽ hỏi lại đoạn thiếu.
            let _ = serve(&stream, &shared);
            let _ = stream.shutdown(Shutdown::Both);
            let me = stream.peer_addr().ok();
            shared.state().open.retain(|s| s.peer_addr().ok() != me);
        });
    }
}

fn serve(stream: &TcpStream, shared: &Shared) -> io::Result<()> {
    let (mut input, mut out) = (BufReader::new(stream), stream);
    let mut block = vec![0; BLOCK];
    while let Some(request) = Request::read(&mut input)? {
        {
            let mut state = shared.state();
            state.last_activity = Instant::now();
            state.requests.push_back(format!("{} {} Range={}", request.method, request.target, request.range.as_deref().unwrap_or("-")));
            if state.requests.len() > KEPT_REQUESTS {
                state.requests.pop_front();
            }
        }
        // PS5 thêm ?product=…&serverIpAddr=… vào sau đường dẫn.
        let path = request.target.split('?').next().unwrap_or_default();
        if path != shared.url_path || !matches!(request.method.as_str(), "GET" | "HEAD") {
            out.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n")?;
            continue;
        }
        let size = shared.size;
        let (range, partial) = match parse_range(request.range.as_deref(), size) {
            Wanted::Whole => (0..size, false),
            Wanted::Part(range) => (range, true),
            Wanted::OutOfFile => {
                write!(out, "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{size}\r\nContent-Length: 0\r\n\r\n")?;
                continue;
            }
        };
        let status = if partial { "206 Partial Content" } else { "200 OK" };
        let content_range = if partial { format!("Content-Range: bytes {}-{}/{size}\r\n", range.start, range.end - 1) } else { String::new() };
        let head = format!(
            "HTTP/1.1 {status}\r\nLast-Modified: Wed, 01 Jan 2025 00:00:00 GMT\r\nContent-Type: application/octet-stream\r\nContent-Length: {}\r\nAccept-Ranges: bytes\r\n{content_range}\r\n",
            range.end - range.start
        );
        out.write_all(head.as_bytes())?;
        if request.method == "HEAD" {
            continue;
        }
        let mut at = range.start;
        while at < range.end {
            let n = usize::try_from(range.end - at).map_or(BLOCK, |left| left.min(BLOCK));
            read_exact_at(&shared.file, &mut block[..n], at)?;
            out.write_all(&block[..n])?;
            let mut state = shared.state();
            state.last_activity = Instant::now();
            state.coverage.add(at..at + n as u64);
            at += n as u64;
        }
    }
    Ok(())
}

struct Request {
    method: String,
    target: String,
    range: Option<String>,
}

impl Request {
    /// `None` = bên kia đóng kết nối giữa hai yêu cầu.
    fn read(input: &mut impl io::BufRead) -> io::Result<Option<Self>> {
        let mut head = input.take(MAX_HEADER);
        let mut line = String::new();
        if head.read_line(&mut line)? == 0 {
            return Ok(None);
        }
        let mut words = line.split_whitespace().map(str::to_owned);
        let (Some(method), Some(target)) = (words.next(), words.next()) else { return Err(io::ErrorKind::InvalidData.into()) };
        let mut range = None;
        loop {
            let mut line = String::new();
            if head.read_line(&mut line)? == 0 {
                return Err(io::ErrorKind::UnexpectedEof.into());
            }
            let line = line.trim_end();
            if line.is_empty() {
                return Ok(Some(Self { method, target, range }));
            }
            if let Some((name, value)) = line.split_once(':')
                && name.trim().eq_ignore_ascii_case("range")
            {
                range = Some(value.trim().to_owned());
            }
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
enum Wanted {
    Whole,
    Part(Range<u64>),
    OutOfFile,
}

/// `bytes=a-b`, `bytes=a-`, `bytes=-n`. Không hiểu được thì gửi cả file, như chuẩn HTTP cho phép.
fn parse_range(header: Option<&str>, size: u64) -> Wanted {
    let Some((from, to)) = header.and_then(|h| h.strip_prefix("bytes=")).and_then(|h| h.split(',').next()).and_then(|h| h.trim().split_once('-')) else {
        return Wanted::Whole;
    };
    let range = match (from.parse::<u64>(), to.parse::<u64>()) {
        (Ok(a), Ok(b)) if a <= b => a..b.saturating_add(1).min(size),
        (Ok(a), Err(_)) if to.is_empty() => a..size,
        (Err(_), Ok(n)) if from.is_empty() => size.saturating_sub(n)..size,
        _ => return Wanted::Whole,
    };
    if range.start < range.end { Wanted::Part(range) } else { Wanted::OutOfFile }
}

/// Các đoạn đã đọc, rời nhau và xếp tăng dần.
#[derive(Default)]
struct Coverage(Vec<Range<u64>>);

impl Coverage {
    fn add(&mut self, new: Range<u64>) {
        // Mọi đoạn chạm vào `new` nằm liền nhau trong danh sách: gộp cả nhóm thành một.
        let first = self.0.partition_point(|r| r.end < new.start);
        let last = self.0.partition_point(|r| r.start <= new.end);
        let touching = &self.0[first..last];
        let start = touching.first().map_or(new.start, |r| r.start.min(new.start));
        let end = touching.last().map_or(new.end, |r| r.end.max(new.end));
        self.0.splice(first..last, std::iter::once(start..end));
    }

    fn total(&self) -> u64 {
        self.0.iter().map(|r| r.end - r.start).sum()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn repeated_and_unordered_reads_count_once() {
        let mut c = Coverage::default();
        for r in [10..20, 40..50, 15..18, 0..5, 20..40, 5..10, 0..50, 60..61] {
            c.add(r);
        }
        assert_eq!((c.0.as_slice(), c.total()), (&[0..50, 60..61][..], 51));
    }

    #[test]
    fn ranges_follow_http_rules() {
        let part = |h: &str| parse_range(Some(h), 100);
        assert_eq!(part("bytes=0-9"), Wanted::Part(0..10));
        assert_eq!(part("bytes=90-"), Wanted::Part(90..100));
        assert_eq!(part("bytes=-10"), Wanted::Part(90..100));
        assert_eq!(part("bytes=-1000"), Wanted::Part(0..100));
        assert_eq!(part("bytes=50-18446744073709551615"), Wanted::Part(50..100));
        assert_eq!(part("bytes=100-"), Wanted::OutOfFile);
        assert_eq!(part("bytes=9-3"), Wanted::Whole);
        assert_eq!(part("items=1-2"), Wanted::Whole);
        assert_eq!(parse_range(None, 100), Wanted::Whole);
    }
}
