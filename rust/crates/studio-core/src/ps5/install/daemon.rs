//! Nói chuyện với daemon cài gói trên PS5 (một dòng JSON hỏi, một dòng JSON đáp).

use std::{
    fs, thread,
    time::{Duration, Instant},
};

use serde_json::{Value, json};

use super::{Ctx, Options, human};
use crate::{Error, Result, error::IoContext as _, job::CancelToken, net::Link};

pub const DAEMON_VERSION: &str = "1.6.5";
pub(super) const PORT: u16 = 9115;
pub(super) const LOADER_PORT: u16 = 9021;
const CONNECT: Duration = Duration::from_secs(5);
const MAX_REPLY: usize = 1 << 20;
/// Daemon của ps5upload 1.6.5, GPL-3.0, nguyên byte từ bản phát hành.
const ELF: &[u8] = include_bytes!("../../../assets/ps5upload/ps5upload-installer.elf");

/// Lời giải thích cho mã lỗi hay gặp của Sony; rỗng nếu không biết.
#[must_use]
pub fn hint(code: u32) -> &'static str {
    match code {
        0x80A3_0002 => "PS5 hết chỗ trống.",
        0x80A3_0003 => "Sony từ chối tham số (tên/ảnh bìa?).",
        0x80A3_0004 => "Chưa cài game gốc (gói này là patch/DLC).",
        0x80A3_0008 => "Bản đã cài bị hỏng — gỡ game rồi cài lại.",
        0x80A3_0009 => "Loại nội dung trong gói không hợp lệ.",
        0x80A3_000C => "Game đang mở — đóng game rồi cài lại.",
        0x80A3_000D => "Gói cần firmware mới hơn.",
        0x80A3_000F => "Content ID patch không khớp game gốc.",
        0x80A3_0011 => "Game gốc sai phiên bản.",
        0x80A3_0017 => "Cần cài DLC (addcont) trước.",
        0x80A3_0019 => "Gói patch không hợp lệ.",
        0x80B2_2404 => "PS5 không kéo được URL: tường lửa Windows chặn cổng, sai IP PC, hoặc server PC đã tắt.",
        _ => "",
    }
}

/// Giá trị JSON thành chữ để hiện: chuỗi bỏ dấu nháy, thiếu thì rỗng.
pub(super) fn text(value: &Value) -> String {
    match value {
        Value::Null => String::new(),
        Value::String(s) => s.clone(),
        other => other.to_string(),
    }
}

#[expect(clippy::cast_possible_truncation, reason = "mã lỗi Sony là 32 bit, daemon có thể gửi dạng có dấu")]
fn sony_code(reply: &Value) -> u32 {
    reply["code"].as_i64().map_or(0, |c| c.cast_unsigned() as u32)
}

#[derive(Debug, Clone)]
pub struct Hello(pub Value);

impl Hello {
    #[must_use]
    pub fn version(&self) -> String {
        text(&self.0["version"])
    }

    fn outdated(&self) -> bool {
        let numbers = |v: &str| v.split('-').next().unwrap_or(v).split('.').map(|n| n.parse().unwrap_or(0)).collect::<Vec<u32>>();
        numbers(&self.version()) < numbers(DAEMON_VERSION)
    }
}

pub(super) struct JobState {
    pub served: u64,
    pub total: u64,
    pub phase: String,
}

impl JobState {
    pub(super) fn finished(&self) -> bool {
        matches!(self.phase.as_str(), "done" | "accepted") || (self.total > 0 && self.served >= self.total)
    }
}

pub(super) struct Daemon<'a> {
    options: &'a Options,
    cancel: &'a CancelToken,
}

impl<'a> Daemon<'a> {
    pub(super) fn new(options: &'a Options, cancel: &'a CancelToken) -> Self {
        Self { options, cancel }
    }

    /// `waiting` được gọi đều đặn trong lúc chờ trả lời.
    pub(super) fn talk(&self, request: &Value, timeout: Duration, mut waiting: impl FnMut()) -> Result<Value> {
        let mut link = Link::connect(&self.options.host, self.options.daemon_port, CONNECT, self.cancel)?;
        // Sony có thể mất cả giờ mới trả lời: giữ kết nối không bị router cắt.
        let _ = socket2::SockRef::from(link.stream()).set_keepalive(true);
        link.write_all(format!("{request}\n").as_bytes(), CONNECT)?;
        let (mut line, mut buf) = (Vec::new(), [0; 4096]);
        while !line.contains(&b'\n') && line.len() < MAX_REPLY {
            match link.read(&mut buf, timeout, &mut waiting)? {
                0 => break,
                n => line.extend_from_slice(&buf[..n]),
            }
        }
        let first = line.split(|b| *b == b'\n').next().unwrap_or_default();
        if first.trim_ascii().is_empty() {
            return Err(Error::corrupt("Daemon đóng kết nối mà không trả lời (daemon bị tắt hoặc PS5 treo?)."));
        }
        serde_json::from_slice(first).map_err(|e| Error::corrupt(format!("Daemon trả lời không đọc được: {e}")))
    }

    /// `None` = daemon chưa chạy.
    pub(super) fn hello(&self) -> Result<Option<Hello>> {
        match self.talk(&json!({"op": "hello"}), CONNECT, || ()) {
            Ok(reply) if reply["ok"] == true => Ok(Some(Hello(reply))),
            Err(Error::Cancelled) => Err(Error::Cancelled),
            _ => Ok(None),
        }
    }

    /// Nạp daemon nếu chưa chạy, đang chạy bản cũ, hoặc được yêu cầu nạp lại.
    pub(super) fn ensure(&self, reload: bool, ctx: Ctx<'_>) -> Result<Hello> {
        if let Some(running) = self.hello()? {
            if !reload && !running.outdated() {
                return Ok(running);
            }
            ctx.log(format!("Tắt daemon {} đang chạy để nạp bản {DAEMON_VERSION}...", running.version()));
            match self.talk(&json!({"op": "stop"}), Duration::from_secs(10), || ()) {
                Ok(r) if r["ok"] != true => return Err(Error::invalid(format!("Daemon từ chối tắt ({}) — đang có lượt cài dở.", text(&r["error"])))),
                Err(Error::Cancelled) => return Err(Error::Cancelled),
                _ => {} // tắt xong thì nó có thể ngắt luôn, không kịp trả lời
            }
            self.cancel.sleep(self.options.timing.tick * 2)?;
        }
        self.send_elf(ctx)?;
        let since = Instant::now();
        while since.elapsed() < self.options.timing.boot_limit {
            self.cancel.sleep(self.options.timing.tick)?;
            let Some(hello) = self.hello()? else { continue };
            let field = |k: &str| text(&hello.0[k]);
            if field("state") == "ready" {
                ctx.log(format!("Daemon sẵn sàng: v{} FW {} escalated={}.", hello.version(), field("fw"), field("escalated")));
                return Ok(hello);
            }
            ctx.log(format!("Daemon trạng thái {}, init_rc {} — chờ...", field("state"), field("init_rc")));
        }
        Err(Error::invalid(format!("Daemon không lên sau {} giây (cổng {}). Xem klog (cổng 3232).", self.options.timing.boot_limit.as_secs(), self.options.daemon_port)))
    }

    fn send_elf(&self, ctx: Ctx<'_>) -> Result<()> {
        let (host, port) = (&self.options.host, self.options.loader_port);
        // Cho phép thử daemon khác mà không phải dựng lại Studio.
        let custom = std::env::var_os("PS5_INSTALLER_ELF").filter(|p| !p.is_empty());
        let elf = match &custom {
            Some(path) => fs::read(path).at(path.as_ref())?,
            None => ELF.to_vec(),
        };
        let send = || {
            let mut link = Link::connect(host, port, CONNECT, self.cancel)?;
            link.write_all(&elf, Duration::from_secs(20))?;
            link.finish_sending()?;
            // elfldr đọc xong rồi mới đóng; cắt sớm là mất phần cuối.
            thread::sleep(Duration::from_millis(100));
            Ok(())
        };
        match send() {
            Err(Error::Cancelled) => Err(Error::Cancelled),
            Err(e) => Err(Error::invalid(format!("Không gửi được daemon tới elfldr {host}:{port} ({e}) — PS5 đã nạp elfldr chưa?"))),
            Ok(()) => {
                ctx.log(format!("Đã gửi ps5upload-installer.elf ({}) tới elfldr {host}:{port}.", human(elf.len() as u64)));
                Ok(())
            }
        }
    }

    /// Gửi lệnh cài và đợi Sony nhận hay từ chối.
    pub(super) fn install(&self, request: &Value, mut tick: impl FnMut()) -> Result<Value> {
        let wait = Duration::from_secs(request["wait_s"].as_u64().unwrap_or(900) + 120);
        let mut last = Instant::now();
        let every = self.options.timing.tick;
        let reply = self.talk(request, wait, || {
            if last.elapsed() >= every {
                last = Instant::now();
                tick();
            }
        });
        let reply = match reply {
            Err(e @ Error::Io { .. }) => return Err(Error::invalid(format!("Mất kết nối daemon khi chờ Sony trả lời: {e}"))),
            other => other?,
        };
        if reply["ok"] == true {
            return Ok(reply);
        }
        let code = sony_code(&reply);
        let error = text(&reply["error"]);
        let what = if code == 0 { error.clone() } else { format!("0x{code:08X}") };
        let mut message = format!("PS5 từ chối cài: {what} {}", text(&reply["hint"])).trim_end().to_owned();
        if !hint(code).is_empty() {
            message.push_str(&format!(" → {}", hint(code)));
        }
        if error == "busy" {
            message.push_str(&format!(" → daemon đang bận job {}; đợi xong hoặc bấm Tắt daemon.", text(&reply["job"])));
        }
        Err(Error::invalid(message))
    }

    pub(super) fn job(&self, id: &Value) -> Result<JobState> {
        let reply = self.talk(&json!({"op": "job", "job": id}), CONNECT, || ())?;
        let number = |k: &str| reply[k].as_u64().unwrap_or(0);
        let state = JobState { served: number("bytes_served"), total: number("total"), phase: text(&reply["phase"]) };
        if reply["ok"] != true {
            return Err(Error::invalid(format!("Daemon: {}", text(&reply["error"]))));
        }
        if state.phase == "failed" {
            let code = sony_code(&reply);
            return Err(Error::invalid(format!("Cài thất bại 0x{code:08X} {}", hint(code)).trim_end()));
        }
        Ok(state)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn old_versions_are_detected_by_number_not_text() {
        let hello = |v: &str| Hello(json!({"version": v}));
        assert!(hello("1.6.4").outdated());
        assert!(hello("1.5.12").outdated());
        assert!(!hello("1.6.5").outdated());
        assert!(!hello("1.10.0-beta").outdated());
    }

    #[test]
    fn signed_and_unsigned_codes_mean_the_same() {
        assert_eq!(sony_code(&json!({"code": 0x80A3_000C_u32})), 0x80A3_000C);
        assert_eq!(sony_code(&json!({"code": 0x80A3_000C_u32.cast_signed()})), 0x80A3_000C);
        assert_eq!(sony_code(&json!({})), 0);
    }
}
