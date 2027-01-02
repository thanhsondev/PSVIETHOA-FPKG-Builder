//! Chạy chương trình đóng gói của Sony dưới nền: đọc chữ nó in ra, huỷ được, không bao giờ bỏ nó chạy một mình.

use std::{
    io::{self, Read},
    os::windows::{io::AsRawHandle as _, process::CommandExt as _},
    path::Path,
    process::{Child, Command, ExitStatus, Stdio},
    sync::{
        atomic::{AtomicUsize, Ordering},
        mpsc,
    },
    time::Duration,
};

use crate::{Error, Result, error::IoContext as _, job::CancelToken};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const POLL: Duration = Duration::from_millis(250);

pub(crate) enum Event<'a> {
    /// Chữ mới in ra; 0 là stdout, 1 là stderr.
    Output(usize, Vec<u8>),
    /// Vài lần mỗi giây, để cập nhật tiến độ.
    Tick(&'a Child),
}

pub(crate) fn command(program: &Path, dir: &Path) -> Command {
    let mut c = Command::new(program);
    c.current_dir(dir).stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped()).creation_flags(CREATE_NO_WINDOW);
    c
}

/// `cores`: số nhân CPU được dùng, 0 là tất cả; đổi giữa chừng thì có tác dụng ở nhịp kế tiếp.
pub(crate) fn run(mut command: Command, program: &Path, cores: &AtomicUsize, cancel: &CancelToken, mut on: impl FnMut(Event)) -> Result<ExitStatus> {
    let mut child = Running(command.spawn().at(program)?);
    let mut limit = 0;
    apply_limit(&child.0, cores, &mut limit).at(program)?;
    let (send, receive) = mpsc::channel();
    let pipes: [Option<Box<dyn Read + Send>>; 2] =
        [child.0.stdout.take().map(|p| Box::new(p) as Box<dyn Read + Send>), child.0.stderr.take().map(|p| Box::new(p) as Box<dyn Read + Send>)];
    std::thread::scope(|scope| -> Result<()> {
        for (i, pipe) in pipes.into_iter().enumerate() {
            let send = send.clone();
            scope.spawn(move || pipe.map(|p| pump(p, |chunk| send.send((i, chunk)).is_ok())));
        }
        drop(send);
        loop {
            if cancel.is_cancelled() {
                // Tắt trước khi rời scope: hai luồng đọc chỉ dừng khi ống bị đóng.
                child.kill();
                return Err(Error::Cancelled);
            }
            match receive.recv_timeout(POLL) {
                Ok((pipe, chunk)) => on(Event::Output(pipe, chunk)),
                Err(mpsc::RecvTimeoutError::Timeout) => {}
                Err(mpsc::RecvTimeoutError::Disconnected) => return Ok(()),
            }
            // Đổi giữa chừng không được thì cứ chạy tiếp với mức cũ.
            let _ = apply_limit(&child.0, cores, &mut limit);
            on(Event::Tick(&child.0));
        }
    })?;
    child.0.wait().at(program)
}

/// Không bao giờ để SDK chạy tiếp khi Studio đã bỏ cuộc.
struct Running(Child);

impl Running {
    fn kill(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

impl Drop for Running {
    fn drop(&mut self) {
        self.kill();
    }
}

fn pump(mut pipe: impl Read, mut send: impl FnMut(Vec<u8>) -> bool) {
    let mut buf = [0u8; 4096];
    loop {
        match pipe.read(&mut buf) {
            Ok(n) if n > 0 && send(buf[..n].to_vec()) => {}
            Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
            _ => return,
        }
    }
}

fn apply_limit(child: &Child, cores: &AtomicUsize, current: &mut usize) -> io::Result<()> {
    let wanted = cores.load(Ordering::Relaxed);
    if wanted == *current {
        return Ok(());
    }
    *current = wanted;
    limit_cores(child, wanted)
}

/// SDK tạo một luồng nén cho mỗi nhân và không có tuỳ chọn giảm: giới hạn bằng số nhân được phép chạy.
fn limit_cores(child: &Child, cores: usize) -> io::Result<()> {
    use windows_sys::Win32::System::Threading::SetProcessAffinityMask;

    let available = std::thread::available_parallelism().map_or(1, usize::from);
    if available >= usize::BITS as usize {
        return Ok(());
    }
    let cores = if cores == 0 { available } else { cores.min(available) };
    #[expect(unsafe_code, reason = "thư viện chuẩn không có hàm giới hạn nhân CPU")]
    // SAFETY: tay cầm tiến trình thuộc về `child`, còn mở suốt lời gọi.
    let ok = unsafe { SetProcessAffinityMask(child.as_raw_handle(), (1 << cores) - 1) };
    if ok == 0 { Err(io::Error::last_os_error()) } else { Ok(()) }
}

#[cfg(test)]
mod tests {
    #![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

    use super::*;

    /// Chương trình con tự in ra số nhân nó được dùng; đổi giữa chừng thì con số phải đổi theo.
    #[test]
    fn the_core_limit_follows_changes_while_running() {
        let program = Path::new(r"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe");
        let mut child = command(program, Path::new("."));
        child.args(["-NoProfile", "-Command", "1..25 | % { $p = Get-Process -Id $PID; [long]$p.ProcessorAffinity; Start-Sleep -Milliseconds 100 }"]);
        let cores = AtomicUsize::new(2);
        let mut seen = String::new();
        let status = run(child, program, &cores, &CancelToken::new(), |event| {
            if let Event::Output(_, chunk) = event {
                seen.push_str(&String::from_utf8_lossy(&chunk));
                cores.store(1, Ordering::Relaxed);
            }
        })
        .unwrap();
        let masks: Vec<&str> = seen.lines().map(str::trim).filter(|l| !l.is_empty()).collect();
        assert!(status.success());
        assert_eq!((masks.first(), masks.last()), (Some(&"3"), Some(&"1")), "{masks:?}");
    }
}
