//! Chạy `orbis-pub-cmd` (Fake PKG tools 3.87) và đọc tiến độ, lỗi từ chữ nó in ra.

use std::{
    fs,
    os::windows::io::AsRawHandle as _,
    path::{Path, PathBuf},
    process::Child,
    sync::atomic::AtomicUsize,
};

use sha2::{Digest as _, Sha256};

use crate::{
    Error, Result,
    error::IoContext as _,
    job::{JobCtx, Progress},
    package::process::{self, Event},
    text::{format_size, hex_lower},
};

const FULL: (&str, &str) = ("orbis-pub-cmd.exe", "9d136a27a0739555329e46b61208b7105d4c5aea5644cbf8052bfed4250d0e1b");
/// Bỏ bước kiểm gói tham chiếu và bước quét khác biệt với base. Vẫn đọc lại gói sau khi ghi: thiếu bước đó máy không cho cài.
const FAST: (&str, &str) = ("orbis-pub-cmd-fast.exe", "9ff56997d84f743dae1c4bcd8769ab9721bf40da471c1e99d6b9fd0f0c3d48fb");
/// Cảnh báo lần nào cũng có, không nói gì về gói đang đóng.
const ROUTINE: [&str; 4] = ["Patched By", "SDK Version", "Publishing Tools Version", "finished with warning"];
/// Phần trăm dành cho lúc ghi gói; còn lại là lúc đọc lại.
const WRITING: f64 = 90.0;

/// Thư mục `native` đi kèm Studio.
#[derive(Debug, Clone)]
pub struct Engine {
    root: PathBuf,
}

/// Một lượt `img_create`. Mọi đường dẫn đưa cho chương trình đã qua bí danh ASCII.
pub(super) struct Job<'a> {
    pub project: &'a Path,
    /// Thư mục nhận gói, theo tên bí danh và tên thật.
    pub output: &'a Path,
    pub real_output: &'a Path,
    pub temp: &'a Path,
    /// Tổng cỡ tệp nguồn, để ước lượng tiến độ.
    pub bytes: u64,
    pub full_digest: bool,
    pub passcode: &'a str,
}

impl Engine {
    /// # Errors
    /// Thư mục thiếu chương trình, hoặc chương trình không đúng bản đã thử trên máy thật.
    pub fn open(root: &Path) -> Result<Self> {
        for (name, expected) in [FULL, FAST] {
            let path = root.join(name);
            let raw = fs::read(&path).at(&path)?;
            if hex_lower(&Sha256::digest(raw)) != expected {
                return Err(Error::invalid(format!("{} không đúng bản đi kèm Studio.", path.display())));
            }
        }
        Ok(Self { root: root.to_owned() })
    }

    /// Thư mục của bộ công cụ.
    #[must_use]
    pub fn root(&self) -> &Path {
        &self.root
    }

    /// Trả về tệp gói vừa tạo trong `job.real_output`.
    pub(super) fn create(&self, job: &Job, ctx: JobCtx) -> Result<PathBuf> {
        let program = self.root.join(if job.full_digest { FULL.0 } else { FAST.0 });
        let mut command = process::command(&program, &self.root);
        command.args(["img_create", "--oformat", "pkg", "--no_progress_bar"]);
        if !job.full_digest {
            command.arg("--skip_digest");
        }
        command.arg("--tmp_path").args([job.temp, job.project, job.output]).env("TEMP", job.temp).env("TMP", job.temp);
        let mut watch = Watch { expected: job.bytes.max(1), ..Watch::default() };
        let status = process::run(command, &program, &AtomicUsize::new(0), ctx.cancel, |event| match event {
            Event::Output(pipe, chunk) => watch.feed(pipe, &chunk, job.passcode, ctx),
            Event::Tick(child) => (ctx.on_progress)(watch.progress(job.real_output, child)),
        })?;
        for pipe in 0..2 {
            watch.feed(pipe, b"\n", job.passcode, ctx);
        }
        if !status.success() && watch.errors.is_empty() {
            watch.errors.push(format!("chương trình dừng với mã {:#X}", status.code().unwrap_or_default()));
        }
        if !watch.errors.is_empty() {
            let shown = watch.errors.len().min(3);
            return Err(Error::invalid(format!("Không đóng được gói PS4: {}", watch.errors[..shown].join("; "))));
        }
        packages(job.real_output).pop().ok_or_else(|| Error::corrupt("Chương trình đóng gói báo xong nhưng không có tệp gói."))
    }
}

fn packages(dir: &Path) -> Vec<PathBuf> {
    fs::read_dir(dir).into_iter().flatten().flatten().map(|e| e.path()).filter(|p| p.extension().is_some_and(|e| e.eq_ignore_ascii_case("pkg"))).collect()
}

#[derive(Default)]
struct Watch {
    lines: [Vec<u8>; 2],
    expected: u64,
    /// Đã ghi xong và đang đọc lại gói.
    reading: bool,
    /// Số byte chương trình đã đọc khi bắt đầu đọc lại.
    read_before: Option<u64>,
    errors: Vec<String>,
}

impl Watch {
    fn feed(&mut self, pipe: usize, chunk: &[u8], passcode: &str, ctx: JobCtx) {
        for &b in chunk {
            if !matches!(b, b'\r' | b'\n') {
                self.lines[pipe].push(b);
                continue;
            }
            let raw = std::mem::take(&mut self.lines[pipe]);
            let line = String::from_utf8_lossy(&raw);
            let Some((tag, body)) = line.trim().strip_prefix('[').and_then(|l| l.split_once(']')) else { continue };
            let body = body.trim().replace(passcode, "[passcode]");
            if body.contains("Calculating image digest") {
                self.reading = true;
            }
            if let Some(size) =
                body.split_once("Image0 Total Size").and_then(|(_, r)| r.trim_start_matches([' ', '=', '\t']).split_once("MiB")).and_then(|(n, _)| n.trim().parse::<u64>().ok())
            {
                self.expected = (size << 20).max(1);
            }
            match tag {
                "Error" if body.contains("Process finished") => {}
                "Error" => {
                    ctx.log(format!("! SDK: {body}"));
                    self.errors.push(body);
                }
                "Warn" if !ROUTINE.iter().any(|r| body.contains(r)) => ctx.log(format!("! SDK: {body}")),
                _ => ctx.log(format!("SDK: {body}")),
            }
        }
    }

    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm")]
    fn progress(&mut self, output: &Path, child: &Child) -> Progress {
        let part = |done: u64| (done as f64 / self.expected as f64).min(1.0);
        let (percent, done, detail) = if self.reading {
            let read = bytes_read(child);
            let done = read.saturating_sub(*self.read_before.get_or_insert(read));
            (WRITING + part(done) * 9.5, done, format!("Đọc lại gói để hoàn tất, {}", format_size(done)))
        } else {
            let done = packages(output).iter().filter_map(|p| fs::metadata(p).ok()).map(|m| m.len()).max().unwrap_or(0);
            (part(done) * WRITING, done, format!("Đang đóng gói, đã ghi {}", format_size(done)))
        };
        Progress { percent, bytes_per_second: 0.0, detail, done, total: self.expected, packed_in: 0, packed_out: 0 }
    }
}

fn bytes_read(child: &Child) -> u64 {
    use windows_sys::Win32::System::Threading::{GetProcessIoCounters, IO_COUNTERS};

    let mut counters = IO_COUNTERS::default();
    #[expect(unsafe_code, reason = "thư viện chuẩn không có hàm hỏi số byte tiến trình đã đọc")]
    // SAFETY: tay cầm tiến trình thuộc về `child`, còn mở suốt lời gọi; `counters` là biến hợp lệ để ghi.
    let ok = unsafe { GetProcessIoCounters(child.as_raw_handle(), &raw mut counters) };
    if ok == 0 { 0 } else { counters.ReadTransferCount }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::job::CancelToken;

    #[test]
    fn output_lines_drive_phase_size_and_errors() {
        let (cancel, log) = (CancelToken::new(), std::sync::Mutex::new(Vec::new()));
        let on_log = |m: &str| log.lock().expect("khoá").push(m.to_owned());
        let ctx = JobCtx { cancel: &cancel, on_progress: &|_| {}, on_log: &on_log };
        let mut w = Watch::default();
        w.feed(0, b"[Debug]\tImage0 Total Size = 1485MiB\r\n[Warn] pass SECRET\n[Err", "SECRET", ctx);
        assert_eq!((w.expected, w.reading, w.errors.len()), (1485 << 20, false, 0));
        w.feed(0, b"or] bad file\n[Debug] Calculating image digest\n", "SECRET", ctx);
        assert_eq!((w.reading, w.errors), (true, vec!["bad file".to_owned()]));
        assert!(!log.into_inner().expect("khoá").iter().any(|l| l.contains("SECRET")));
    }
}
