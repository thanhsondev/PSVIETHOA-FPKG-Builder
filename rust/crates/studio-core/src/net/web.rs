//! Tải tệp từ web bằng WinHTTP của Windows: có TLS, theo proxy của máy, huỷ được ngay.
#![expect(unsafe_code, reason = "WinHTTP và kho chứng chỉ của Windows chỉ có giao diện C")]

use std::{
    ffi::{CString, c_void},
    io,
    ptr::{null, null_mut},
    thread,
    time::Duration,
};

use crossbeam_channel::{RecvTimeoutError, Sender, bounded};
use windows_sys::Win32::{
    Networking::WinHttp::{
        ERROR_WINHTTP_CANNOT_CONNECT, ERROR_WINHTTP_NAME_NOT_RESOLVED, ERROR_WINHTTP_SECURE_FAILURE, ERROR_WINHTTP_TIMEOUT, SECURITY_FLAG_IGNORE_UNKNOWN_CA,
        WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_DISABLE_AUTHENTICATION, WINHTTP_DISABLE_COOKIES, WINHTTP_DISABLE_REDIRECTS, WINHTTP_FLAG_SECURE,
        WINHTTP_OPTION_DISABLE_FEATURE, WINHTTP_OPTION_SECURITY_FLAGS, WINHTTP_OPTION_SERVER_CERT_CONTEXT, WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_QUERY_LOCATION,
        WINHTTP_QUERY_STATUS_CODE, WinHttpCloseHandle, WinHttpConnect, WinHttpOpen, WinHttpOpenRequest, WinHttpQueryHeaders, WinHttpQueryOption, WinHttpReadData,
        WinHttpReceiveResponse, WinHttpSendRequest, WinHttpSetOption, WinHttpSetTimeouts,
    },
    Security::Cryptography::{
        CERT_CHAIN_CONTEXT, CERT_CHAIN_ENGINE_CONFIG, CERT_CHAIN_PARA, CERT_CONTEXT, CERT_STORE_ADD_ALWAYS, CERT_STORE_PROV_MEMORY, CertAddEncodedCertificateToStore,
        CertCloseStore, CertCreateCertificateChainEngine, CertFreeCertificateChain, CertFreeCertificateChainEngine, CertFreeCertificateContext, CertGetCertificateChain,
        CertOpenStore, HCERTCHAINENGINE, HCERTSTORE, USAGE_MATCH_TYPE_AND, X509_ASN_ENCODING,
    },
};

use crate::{Error, Result, job::CancelToken};

/// Số lần hỏi tối đa khi máy chủ cứ chuyển sang địa chỉ khác.
const MAX_HOPS: usize = 6;
const BLOCK: usize = 64 << 10;
/// Mili giây chờ mỗi bước: tìm tên máy, nối, gửi, nhận.
const TIMEOUTS: [i32; 4] = [15_000, 15_000, 30_000, 30_000];
const SERVER_AUTH: &str = "1.3.6.1.5.5.7.3.1";

/// Máy chủ dùng chứng chỉ gốc riêng mà Windows không biết: với đúng máy này, chấp nhận thêm chứng chỉ do `root` ký.
#[derive(Clone, Copy)]
pub(crate) struct Pin {
    pub host: &'static str,
    /// Chứng chỉ gốc dạng DER.
    pub root: &'static [u8],
}

/// Địa chỉ đã tách.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Url {
    secure: bool,
    host: String,
    port: u16,
    /// Từ dấu `/` đầu tiên, kể cả phần sau `?`.
    target: String,
}

impl std::fmt::Display for Url {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let (scheme, usual) = if self.secure { ("https", 443) } else { ("http", 80) };
        write!(f, "{scheme}://{}", self.host)?;
        if self.port != usual {
            write!(f, ":{}", self.port)?;
        }
        f.write_str(&self.target)
    }
}

impl Url {
    /// # Errors
    /// Không phải địa chỉ http / https đầy đủ, hoặc có kèm tên đăng nhập.
    pub(crate) fn parse(text: &str) -> Result<Self> {
        let bad = || Error::invalid(format!("Địa chỉ không dùng được, phải có dạng https://máy/đường/dẫn: {text}"));
        let (scheme, rest) = text.trim().split_once("://").ok_or_else(bad)?;
        let secure = match scheme.to_ascii_lowercase().as_str() {
            "https" => true,
            "http" => false,
            _ => return Err(bad()),
        };
        let rest = rest.split('#').next().unwrap_or_default();
        let (site, target) = rest.split_at(rest.find(['/', '?']).unwrap_or(rest.len()));
        let (host, port) = match site.split_once(':') {
            Some((host, port)) => (host, port.parse().map_err(|_| bad())?),
            None => (site, if secure { 443 } else { 80 }),
        };
        let plain = |c: char| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_');
        if host.is_empty() || !host.chars().all(plain) || target.chars().any(|c| c.is_control() || c == ' ') {
            return Err(bad());
        }
        let target = if target.starts_with('/') { target.to_owned() } else { format!("/{target}") };
        Ok(Self { secure, host: host.to_ascii_lowercase(), port, target })
    }

    /// Địa chỉ ghi trong tài liệu tải từ `self`: đầy đủ, hoặc tính từ chỗ của tài liệu đó.
    pub(crate) fn join(&self, text: &str) -> Result<Self> {
        let text = text.trim();
        if text.contains("://") {
            return Self::parse(text);
        }
        if let Some(rest) = text.strip_prefix("//") {
            return Self::parse(&format!("{}://{rest}", if self.secure { "https" } else { "http" }));
        }
        let folder = &self.path()[..=self.path().rfind('/').unwrap_or(0)];
        let target = if text.starts_with('/') { text.to_owned() } else { format!("{folder}{text}") };
        Self::parse(&Self { target, ..self.clone() }.to_string())
    }

    /// Đường dẫn, không kể phần sau `?`.
    pub(crate) fn path(&self) -> &str {
        self.target.split('?').next().unwrap_or_default()
    }

    /// Đường dẫn có tận cùng là `end` (chữ thường) không.
    pub(crate) fn ends_with(&self, end: &str) -> bool {
        self.path().to_ascii_lowercase().ends_with(end)
    }
}

/// Cách tải: các chứng chỉ gốc riêng được nhận thêm, và cờ huỷ.
#[derive(Clone, Copy)]
pub(crate) struct Web<'a> {
    pub pins: &'static [Pin],
    pub cancel: &'a CancelToken,
}

/// Nơi nhận từng khối, kèm cỡ máy chủ báo trước.
type Sink<'a> = dyn FnMut(&[u8], Option<u64>) -> Result<()> + 'a;

enum Part {
    /// Cỡ máy chủ báo trước, nếu có.
    Start(Option<u64>),
    Data(Vec<u8>),
    Moved(String),
}

impl Web<'_> {
    /// Tải `url` rồi đưa từng khối cho `sink`. Quá `limit` byte thì dừng.
    pub(crate) fn get(&self, url: &Url, limit: u64, mut sink: impl FnMut(&[u8], Option<u64>) -> Result<()>) -> Result<()> {
        let mut url = url.clone();
        for _ in 0..MAX_HOPS {
            match self.hop(&url, limit, &mut sink)? {
                None => return Ok(()),
                Some(to) => {
                    let next = url.join(&to)?;
                    if url.secure && !next.secure {
                        return Err(Error::invalid(format!("{url} chuyển sang địa chỉ không mã hoá, từ chối.")));
                    }
                    url = next;
                }
            }
        }
        Err(Error::invalid("Máy chủ chuyển hướng quá nhiều lần."))
    }

    /// Tài liệu nhỏ, giữ cả trong bộ nhớ.
    pub(crate) fn small(&self, url: &Url, limit: u64) -> Result<Vec<u8>> {
        let mut all = Vec::new();
        self.get(url, limit, |block, _| {
            all.extend_from_slice(block);
            Ok(())
        })?;
        Ok(all)
    }

    /// Một lần hỏi. Trả về nơi máy chủ bảo chuyển tới.
    fn hop(&self, url: &Url, limit: u64, sink: &mut Sink) -> Result<Option<String>> {
        let (send, receive) = bounded(8);
        // WinHTTP chờ mạng là đứng luôn ở đó; để nó ở luồng riêng thì bấm Huỷ có tác dụng ngay.
        let (asked, pins) = (url.clone(), self.pins);
        thread::spawn(move || {
            if let Err(e) = request(&asked, pins, &send) {
                let _ = send.send(Err(e));
            }
        });
        let (mut size, mut done) = (None, 0);
        loop {
            self.cancel.check()?;
            let part = match receive.recv_timeout(Duration::from_millis(100)) {
                Ok(part) => part?,
                Err(RecvTimeoutError::Timeout) => continue,
                Err(RecvTimeoutError::Disconnected) => break,
            };
            match part {
                Part::Moved(to) => return Ok(Some(to)),
                Part::Start(length) => size = length,
                Part::Data(block) => {
                    done += block.len() as u64;
                    if done <= limit {
                        sink(&block, size)?;
                    }
                }
            }
            if done.max(size.unwrap_or(0)) > limit {
                return Err(Error::invalid(format!("{url} lớn hơn mức cho phép ({}).", crate::text::format_size(limit))));
            }
        }
        if size.is_some_and(|s| s != done) {
            return Err(Error::corrupt(format!("{url} mới tải được một phần thì đứt kết nối.")));
        }
        Ok(None)
    }
}

// ── WinHTTP ──

struct Handle(*mut c_void);

impl Handle {
    fn new(raw: *mut c_void) -> std::result::Result<Self, u32> {
        if raw.is_null() { Err(last_error()) } else { Ok(Self(raw)) }
    }
}

impl Drop for Handle {
    fn drop(&mut self) {
        // SAFETY: tay cầm hợp lệ do WinHTTP trao, đóng đúng một lần.
        unsafe { WinHttpCloseHandle(self.0) };
    }
}

fn last_error() -> u32 {
    io::Error::last_os_error().raw_os_error().unwrap_or(0).cast_unsigned()
}

fn explain(url: &Url, code: u32) -> Error {
    let why = match code {
        ERROR_WINHTTP_NAME_NOT_RESOLVED => "không tìm thấy máy chủ, xem lại mạng".to_owned(),
        ERROR_WINHTTP_CANNOT_CONNECT => "không nối được tới máy chủ".to_owned(),
        ERROR_WINHTTP_TIMEOUT => "máy chủ không trả lời".to_owned(),
        ERROR_WINHTTP_SECURE_FAILURE => "chứng chỉ của máy chủ không đáng tin".to_owned(),
        code => format!("tải không được, mã {code}"),
    };
    Error::invalid(format!("{url}: {why}."))
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

fn check(ok: i32) -> std::result::Result<(), u32> {
    if ok == 0 { Err(last_error()) } else { Ok(()) }
}

fn set_flags(request: &Handle, option: u32, flags: u32) -> std::result::Result<(), u32> {
    // SAFETY: tuỳ chọn này nhận một số 4 byte, chỉ đọc trong lời gọi.
    check(unsafe { WinHttpSetOption(request.0, option, (&raw const flags).cast(), 4) })
}

fn header(request: &Handle, which: u32) -> Option<String> {
    let mut text = vec![0_u16; 4096];
    let mut bytes = 8192;
    // SAFETY: `text` rộng đúng `bytes` byte; WinHTTP ghi lại số byte đã dùng, không kể số 0 ở cuối.
    let ok = unsafe { WinHttpQueryHeaders(request.0, which, null(), text.as_mut_ptr().cast(), &raw mut bytes, null_mut()) };
    (ok != 0).then(|| String::from_utf16_lossy(&text[..bytes as usize / 2]))
}

fn request(url: &Url, pins: &[Pin], out: &Sender<Result<Part>>) -> Result<()> {
    let fail = |code| explain(url, code);
    // SAFETY: các con trỏ NULL là giá trị cho phép. Không ghi tên chương trình vào yêu cầu.
    let session = Handle::new(unsafe { WinHttpOpen(null(), WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, null(), null(), 0) }).map_err(fail)?;
    let [resolve, connect, send, receive] = TIMEOUTS;
    // SAFETY: `session` hợp lệ.
    check(unsafe { WinHttpSetTimeouts(session.0, resolve, connect, send, receive) }).map_err(fail)?;
    let host = wide(&url.host);
    // SAFETY: `host` kết thúc bằng 0 và sống suốt lời gọi.
    let site = Handle::new(unsafe { WinHttpConnect(session.0, host.as_ptr(), url.port, 0) }).map_err(fail)?;
    let pin = pins.iter().find(|p| url.secure && p.host == url.host);
    let request = match (ask(&site, url, false), pin) {
        // Máy có chứng chỉ gốc riêng: hỏi lại, và phải qua được chứng chỉ đó mới đọc.
        (Err(ERROR_WINHTTP_SECURE_FAILURE), Some(pin)) => {
            let request = ask(&site, url, true).map_err(fail)?;
            if !signed_by(&request, pin.root) {
                return Err(fail(ERROR_WINHTTP_SECURE_FAILURE));
            }
            request
        }
        (other, _) => other.map_err(fail)?,
    };
    let status: u16 = header(&request, WINHTTP_QUERY_STATUS_CODE).and_then(|s| s.parse().ok()).unwrap_or(0);
    if (300..400).contains(&status)
        && let Some(to) = header(&request, WINHTTP_QUERY_LOCATION)
    {
        let _ = out.send(Ok(Part::Moved(to)));
        return Ok(());
    }
    if !(200..300).contains(&status) {
        return Err(Error::invalid(format!("{url}: máy chủ trả lời HTTP {status}.")));
    }
    let _ = out.send(Ok(Part::Start(header(&request, WINHTTP_QUERY_CONTENT_LENGTH).and_then(|s| s.parse().ok()))));
    loop {
        let (mut block, mut read) = (vec![0; BLOCK], 0);
        // SAFETY: `block` rộng `BLOCK` byte và chỉ hàm này giữ.
        check(unsafe { WinHttpReadData(request.0, block.as_mut_ptr().cast(), u32::try_from(BLOCK).unwrap_or(0), &raw mut read) }).map_err(fail)?;
        block.truncate(read as usize);
        // Hết dữ liệu, hoặc bên nhận đã thôi.
        if read == 0 || out.send(Ok(Part::Data(block))).is_err() {
            return Ok(());
        }
    }
}

/// Gửi yêu cầu và chờ phần đầu của trả lời.
fn ask(site: &Handle, url: &Url, any_root: bool) -> std::result::Result<Handle, u32> {
    let (verb, target) = (wide("GET"), wide(&url.target));
    // SAFETY: các chuỗi kết thúc bằng 0 và sống suốt lời gọi; các con trỏ NULL là giá trị cho phép.
    let request = Handle::new(unsafe { WinHttpOpenRequest(site.0, verb.as_ptr(), target.as_ptr(), null(), null(), null(), if url.secure { WINHTTP_FLAG_SECURE } else { 0 }) })?;
    set_flags(&request, WINHTTP_OPTION_DISABLE_FEATURE, WINHTTP_DISABLE_REDIRECTS | WINHTTP_DISABLE_COOKIES | WINHTTP_DISABLE_AUTHENTICATION)?;
    if any_root {
        // Tên máy, hạn dùng và mục đích của chứng chỉ vẫn do Windows kiểm.
        set_flags(&request, WINHTTP_OPTION_SECURITY_FLAGS, SECURITY_FLAG_IGNORE_UNKNOWN_CA)?;
    }
    // SAFETY: yêu cầu không có phần thân hay dòng đầu thêm vào.
    check(unsafe { WinHttpSendRequest(request.0, null(), 0, null(), 0, 0, 0) })?;
    // SAFETY: `request` hợp lệ, tham số sau phải là NULL.
    check(unsafe { WinHttpReceiveResponse(request.0, null_mut()) })?;
    Ok(request)
}

// ── chứng chỉ ──

struct Certificate(*const CERT_CONTEXT);

impl Drop for Certificate {
    fn drop(&mut self) {
        // SAFETY: con trỏ do Windows trao cho ta giữ, trả đúng một lần.
        unsafe { CertFreeCertificateContext(self.0) };
    }
}

fn signed_by(request: &Handle, root: &[u8]) -> bool {
    let (mut raw, mut size) = (null::<CERT_CONTEXT>(), u32::try_from(size_of::<*const CERT_CONTEXT>()).unwrap_or(0));
    // SAFETY: tuỳ chọn này ghi ra một con trỏ chứng chỉ mà ta phải trả lại.
    let ok = unsafe { WinHttpQueryOption(request.0, WINHTTP_OPTION_SERVER_CERT_CONTEXT, (&raw mut raw).cast(), &raw mut size) };
    if ok == 0 || raw.is_null() {
        return false;
    }
    trusted(&Certificate(raw), root)
}

/// Chứng chỉ dẫn về đúng `root`, còn hạn và dành cho máy chủ web.
fn trusted(certificate: &Certificate, root: &[u8]) -> bool {
    struct Store(HCERTSTORE);
    impl Drop for Store {
        fn drop(&mut self) {
            // SAFETY: kho do hàm này mở, đóng đúng một lần.
            unsafe { CertCloseStore(self.0, 0) };
        }
    }
    struct Engine(HCERTCHAINENGINE);
    impl Drop for Engine {
        fn drop(&mut self) {
            // SAFETY: như trên.
            unsafe { CertFreeCertificateChainEngine(self.0) };
        }
    }
    let size = |n: usize| u32::try_from(n).unwrap_or(0);
    let Ok(usage) = CString::new(SERVER_AUTH) else { return false };
    // SAFETY: các cấu trúc được điền cỡ đúng và sống suốt lời gọi; mọi tay cầm được kiểm tra trước khi dùng, và trả lại khi ra khỏi hàm.
    unsafe {
        let store = Store(CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, null()));
        if store.0.is_null() || CertAddEncodedCertificateToStore(store.0, X509_ASN_ENCODING, root.as_ptr(), size(root.len()), CERT_STORE_ADD_ALWAYS, null_mut()) == 0 {
            return false;
        }
        let config = CERT_CHAIN_ENGINE_CONFIG { cbSize: size(size_of::<CERT_CHAIN_ENGINE_CONFIG>()), hExclusiveRoot: store.0, ..Default::default() };
        let mut engine = Engine(null_mut());
        if CertCreateCertificateChainEngine(&raw const config, &raw mut engine.0) == 0 {
            return false;
        }
        let mut names = [usage.as_ptr().cast_mut().cast::<u8>()];
        let mut wanted = CERT_CHAIN_PARA { cbSize: size(size_of::<CERT_CHAIN_PARA>()), ..Default::default() };
        wanted.RequestedUsage.dwType = USAGE_MATCH_TYPE_AND;
        wanted.RequestedUsage.Usage.cUsageIdentifier = 1;
        wanted.RequestedUsage.Usage.rgpszUsageIdentifier = names.as_mut_ptr();
        let mut chain: *mut CERT_CHAIN_CONTEXT = null_mut();
        let sent_along = (*certificate.0).hCertStore;
        if CertGetCertificateChain(engine.0, certificate.0, null(), sent_along, &raw const wanted, 0, null(), &raw mut chain) == 0 || chain.is_null() {
            return false;
        }
        let errors = (*chain).TrustStatus.dwErrorStatus;
        CertFreeCertificateChain(chain);
        errors == 0
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use std::{
        collections::HashMap,
        io::{BufRead as _, BufReader, Write as _},
        net::TcpListener,
        sync::Arc,
    };

    use windows_sys::Win32::Security::Cryptography::CertCreateCertificateContext;

    use super::*;

    const CA: &[u8] = include_bytes!("../../tests/support/tls/ca.der");
    const LEAF: &[u8] = include_bytes!("../../tests/support/tls/leaf.der");

    /// Máy chủ web giả trên máy này: đường dẫn → cả câu trả lời. Đường dẫn khác thì 404.
    pub(crate) fn serve(make: impl FnOnce(&str) -> Vec<(&'static str, Vec<u8>)>) -> String {
        let listener = TcpListener::bind("127.0.0.1:0").expect("cổng");
        let base = format!("http://127.0.0.1:{}", listener.local_addr().expect("cổng").port());
        let pages: Arc<HashMap<_, _>> = Arc::new(make(&base).into_iter().collect());
        thread::spawn(move || {
            for mut stream in listener.incoming().flatten() {
                let pages = Arc::clone(&pages);
                thread::spawn(move || {
                    let mut lines = BufReader::new(&stream).lines().map_while(io::Result::ok);
                    let path = lines.next().and_then(|l| l.split(' ').nth(1).map(str::to_owned)).unwrap_or_default();
                    lines.find(String::is_empty);
                    let _ = stream.write_all(pages.get(path.as_str()).map_or(b"HTTP/1.1 404 Khong co\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Vec::as_slice));
                });
            }
        });
        base
    }

    pub(crate) fn page(body: &[u8]) -> Vec<u8> {
        [format!("HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).as_bytes(), body].concat()
    }

    fn moved(to: &str) -> Vec<u8> {
        format!("HTTP/1.1 302 Di\r\nLocation: {to}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").into_bytes()
    }

    fn get(url: &str) -> Result<Vec<u8>> {
        Web { pins: &[], cancel: &CancelToken::new() }.small(&Url::parse(url)?, 1000)
    }

    #[test]
    fn pages_arrive_whole_and_redirects_are_followed() {
        let base = serve(|base| {
            vec![
                ("/a/b?x=1", page(b"abc")),
                ("/a/go", moved("b?x=1")),
                ("/vong", moved(&format!("{base}/vong"))),
                ("/to", page(&[0; 1001])),
                ("/dut", b"HTTP/1.1 200 OK\r\nContent-Length: 9\r\nConnection: close\r\n\r\nabc".to_vec()),
            ]
        });
        assert_eq!(get(&format!("{base}/a/go")).expect("tải"), b"abc");
        for (path, why) in [("vong", "chuyển hướng quá nhiều"), ("to", "lớn hơn"), ("khong", "HTTP 404")] {
            let e = get(&format!("{base}/{path}")).expect_err(path).to_string();
            assert!(e.contains(why), "{path}: {e}");
        }
        assert!(get(&format!("{base}/dut")).is_err(), "thiếu dữ liệu thì phải báo lỗi");
    }

    #[test]
    fn cancelling_does_not_wait_for_the_server() {
        let listener = TcpListener::bind("127.0.0.1:0").expect("cổng");
        let url = Url::parse(&format!("http://127.0.0.1:{}/", listener.local_addr().expect("cổng").port())).expect("địa chỉ");
        let cancel = CancelToken::new();
        let stop = cancel.clone();
        thread::spawn(move || {
            thread::sleep(Duration::from_millis(100));
            stop.cancel();
        });
        let start = std::time::Instant::now();
        assert!(Web { pins: &[], cancel: &cancel }.small(&url, 10).expect_err("huỷ").is_cancelled());
        assert!(start.elapsed() < Duration::from_secs(3));
    }

    #[test]
    fn addresses_are_parsed_and_joined() {
        let url = Url::parse("HTTPS://Sgst.Example.net/x/y/m.json?k=/v").expect("địa chỉ");
        assert_eq!(url.to_string(), "https://sgst.example.net/x/y/m.json?k=/v");
        assert_eq!(url.path(), "/x/y/m.json");
        for (text, want) in [("a.pkg", "https://sgst.example.net/x/y/a.pkg"), ("/a", "https://sgst.example.net/a"), ("//b/c", "https://b/c"), ("http://d:81", "http://d:81/")] {
            assert_eq!(url.join(text).expect("ghép").to_string(), want);
        }
        for bad in ["", "x", "ftp://a/b", "https://", "https://u:p@a/b", "https://a b/", "https://a:x/", "file:///C:/x"] {
            assert!(Url::parse(bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn only_the_pinned_root_is_trusted() {
        // SAFETY: Windows chép dữ liệu chứng chỉ ra ngay trong lời gọi.
        let leaf = Certificate(unsafe { CertCreateCertificateContext(X509_ASN_ENCODING, LEAF.as_ptr(), u32::try_from(LEAF.len()).expect("cỡ")) });
        assert!(trusted(&leaf, CA));
        assert!(!trusted(&leaf, include_bytes!("../ps5/fpkg/sony_metadata_root.der")));
        assert!(!trusted(&leaf, LEAF) || CA == LEAF);
        assert!(!trusted(&leaf, b"rac"));
    }

    /// Cần `openssl s_server` nghe ở `127.0.0.1:STUDIO_TLS_PORT` với `leaf.pem`, xem nhật ký dự án.
    #[test]
    #[ignore = "cần máy chủ TLS thử"]
    fn private_root_works_over_real_tls() {
        static PINS: [Pin; 1] = [Pin { host: "localhost", root: CA }];
        let port = std::env::var("STUDIO_TLS_PORT").expect("STUDIO_TLS_PORT");
        let (cancel, url) = (CancelToken::new(), Url::parse(&format!("https://localhost:{port}/")).expect("địa chỉ"));
        assert!(!Web { pins: &PINS, cancel: &cancel }.small(&url, 1 << 20).expect("chứng chỉ của ta").is_empty());
        assert!(Web { pins: &[], cancel: &cancel }.small(&url, 1 << 20).expect_err("Windows không biết chứng chỉ này").to_string().contains("không đáng tin"));
    }
}
