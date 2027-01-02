//! Chạy chương trình của Sony Publishing Tools và đọc tiến độ, lỗi từ chữ nó in ra.

use std::{
    fs,
    path::{Path, PathBuf},
    process::Command,
    sync::atomic::AtomicUsize,
};

use crate::{
    Error, Result,
    error::IoContext as _,
    job::{JobCtx, Progress},
    package::process::{self, Event},
};

/// Thanh tiến độ của img_create dài đúng 51 dấu "=".
const BAR_WIDTH: usize = 51;

/// Thư mục `sony-sdk` đi kèm Studio.
#[derive(Debug, Clone)]
pub struct Toolkit {
    root: PathBuf,
}

impl Toolkit {
    /// # Errors
    /// Thư mục không có Publishing Tools.
    pub fn open(root: &Path) -> Result<Self> {
        let kit = Self { root: root.to_owned() };
        match [kit.publisher(), kit.converter()].into_iter().find(|p| !p.is_file()) {
            None => Ok(kit),
            Some(missing) => Err(Error::invalid(format!("Thiếu bộ công cụ SDK Sony: {}", missing.display()))),
        }
    }

    /// Thư mục của bộ công cụ.
    #[must_use]
    pub fn root(&self) -> &Path {
        &self.root
    }

    fn publisher(&self) -> PathBuf {
        self.root.join(r"toolchain\prospero-pub-cmd.exe")
    }

    fn converter(&self) -> PathBuf {
        self.root.join("prospero-dds2png.exe")
    }

    fn command(&self, program: &Path) -> Command {
        process::command(program, &self.root.join("toolchain"))
    }

    pub(super) fn dds_to_png(&self, dds: &Path, png: &Path, alpha: bool) -> Result<()> {
        let mut command = self.command(&self.converter());
        command.args([dds, png]);
        if alpha {
            command.arg("--preserve-alpha");
        }
        let out = command.output().at(&self.converter())?;
        if out.status.success() {
            return Ok(());
        }
        let text = String::from_utf8_lossy(&out.stdout).into_owned() + &String::from_utf8_lossy(&out.stderr);
        Err(Error::corrupt(format!("Không chuyển được {} sang PNG: {}", dds.display(), text.trim())))
    }

    /// Đóng gói. `Ok(Err(…))`: SDK chạy xong nhưng báo lỗi, danh sách là các dòng `[Error]`.
    pub(super) fn create_image(&self, image: &Image, ctx: JobCtx) -> Result<Result<Vec<String>, Vec<String>>> {
        let program = self.publisher();
        let mut command = self.command(&program);
        command.args(image.arguments()).env("TEMP", image.temp).env("TMP", image.temp);
        let mut output = Output::default();
        let status = process::run(command, &program, image.cores, ctx.cancel, |event| match event {
            Event::Output(pipe, chunk) => output.feed(pipe, &chunk, ctx),
            Event::Tick(_) => (ctx.on_progress)(output.progress(fs::metadata(image.raw).map_or(0, |m| m.len()))),
        })?;
        output.flush(ctx);
        if !status.success() && output.errors.is_empty() {
            output.errors.push(exit_hint(status.code().unwrap_or_default()));
        }
        if output.errors.is_empty() && !image.raw.is_file() {
            output.errors.push("SDK báo xong nhưng không có tệp gói".to_owned());
        }
        Ok(if output.errors.is_empty() { Ok(output.warnings) } else { Err(output.errors) })
    }
}

/// Một lượt `img_create`. Mọi đường dẫn đã qua bí danh ASCII, trừ `raw` để theo dõi cỡ tệp.
pub(super) struct Image<'a> {
    pub project: String,
    pub output: String,
    pub raw: &'a Path,
    pub level: i8,
    pub temp: &'a Path,
    /// 0: dùng mọi nhân.
    pub cores: &'a AtomicUsize,
}

impl Image<'_> {
    fn arguments(&self) -> Vec<String> {
        let mut a = vec!["img_create".to_owned(), "--oformat".into(), "nwonly".into(), "--compression_level".into(), self.level.to_string()];
        a.extend([self.project.clone(), self.output.clone()]);
        a
    }
}

fn exit_hint(code: i32) -> String {
    let hint = match code.cast_unsigned() {
        0xC000_0135 => " (thiếu Visual C++ 2015-2022 x64)",
        0xC000_007B => " (sai bản 32 / 64 bit của một DLL)",
        _ => "",
    };
    format!("SDK dừng với mã {code:#X}{hint}")
}

/// Cảnh báo lần nào cũng có, không nói gì về gói đang đóng.
const ROUTINE: [&str; 7] = [
    "version of the SDK toolchain is invalid or missing",
    "(online check)",
    "has not been built for submission",
    "- Perform package verification",
    "- Rebuild the package for submission",
    "Process finished with warning(s)",
    "compression level is below the recommended level",
];

#[derive(Default)]
struct Output {
    lines: [Vec<u8>; 2],
    /// Đã thấy khung `|____.` nên các dấu "=" sau đó là tiến độ.
    bar: bool,
    marks: usize,
    errors: Vec<String>,
    warnings: Vec<String>,
}

impl Output {
    fn feed(&mut self, pipe: usize, chunk: &[u8], ctx: JobCtx) {
        for &b in chunk {
            match b {
                b'\r' | b'\n' => self.end_line(pipe, ctx),
                b'=' if pipe == 0 && self.bar => self.marks += 1,
                b => self.lines[pipe].push(b),
            }
        }
    }

    fn flush(&mut self, ctx: JobCtx) {
        self.end_line(0, ctx);
        self.end_line(1, ctx);
    }

    fn end_line(&mut self, pipe: usize, ctx: JobCtx) {
        let raw = std::mem::take(&mut self.lines[pipe]);
        let line = String::from_utf8_lossy(&raw);
        let line = line.trim();
        if line.starts_with("|____") {
            (self.bar, self.marks) = (true, 0);
            return;
        }
        if self.marks > 0 {
            self.bar = false;
        }
        let Some((tag, body)) = line.strip_prefix('[').and_then(|l| l.split_once(']')) else { return };
        let body = body.trim();
        match tag {
            "Error" => {
                ctx.log(format!("! SDK: {body}"));
                self.errors.push(body.to_owned());
            }
            "Warn" if !ROUTINE.iter().any(|r| body.contains(r)) => {
                ctx.log(format!("! SDK: {body}"));
                self.warnings.push(body.to_owned());
            }
            _ => ctx.log(format!("SDK: {body}")),
        }
    }

    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm")]
    fn progress(&self, written: u64) -> Progress {
        let percent = (self.marks as f64 * 100.0 / BAR_WIDTH as f64).min(100.0);
        Progress {
            percent,
            bytes_per_second: 0.0,
            detail: format!("SDK Sony đang nén, đã ghi {}", crate::text::format_size(written)),
            done: written,
            total: 0,
            packed_in: 0,
            packed_out: 0,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::job::CancelToken;

    fn parse(chunks: &[&str]) -> (Output, f64, Vec<String>) {
        let (cancel, log) = (CancelToken::new(), std::sync::Mutex::new(Vec::new()));
        let on_log = |m: &str| log.lock().expect("khoá").push(m.to_owned());
        let ctx = JobCtx { cancel: &cancel, on_progress: &|_| {}, on_log: &on_log };
        let mut out = Output::default();
        for c in chunks {
            out.feed(0, c.as_bytes(), ctx);
        }
        let percent = out.progress(0).percent;
        out.flush(ctx);
        (out, percent, log.into_inner().expect("khoá"))
    }

    #[test]
    fn progress_bar_counts_only_after_the_ruler() {
        let half = "=".repeat(BAR_WIDTH / 3);
        let (_, percent, _) = parse(&["a=b=c\n0   20\n|____.____|\n", &half]);
        assert!((percent - 100.0 / 3.0).abs() < 0.01);
    }

    #[test]
    fn errors_and_real_warnings_are_kept() {
        let (out, _, log) = parse(&[
            "[Debug]\tstart\r\n[Warn]\tThe version of the SDK toolchain is invalid or missing.\n",
            "[Warn]\tsomething odd\n[Err",
            "or]\tFormat of the param file is not valid.",
        ]);
        assert_eq!(out.errors, ["Format of the param file is not valid."]);
        assert_eq!(out.warnings, ["something odd"]);
        assert_eq!(log.len(), 4);
    }

    #[test]
    fn arguments_match_the_toolkit_script() {
        let image = Image { project: "a.gp5".into(), output: "a.pkg".into(), raw: Path::new("a.pkg"), level: 4, temp: Path::new("t"), cores: &AtomicUsize::new(0) };
        assert_eq!(image.arguments().join(" "), "img_create --oformat nwonly --compression_level 4 a.gp5 a.pkg");
    }
}
