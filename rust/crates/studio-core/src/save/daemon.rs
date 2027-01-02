//! Trình giải mã save cũ trên PS5 (giao thức nhị phân, cổng tự chọn): 1 = giải mã và ký, 3 = chép vào máy, 0xFE = hỏi thăm.

use std::time::Duration;

use super::{
    Options,
    files::{Files, unzip, zip_files},
};
use crate::{Error, Result, job::CancelToken, net::Link};

const CONNECT: Duration = Duration::from_secs(10);
const WORK: Duration = Duration::from_secs(600);
const MAX_MESSAGE: usize = 4096;
const MAX_ZIP: u64 = 4 << 30;

struct Session(Link, Duration);

impl Session {
    fn open(o: &Options, op: u8, data: &[u8], idle: Duration, cancel: &CancelToken) -> Result<Self> {
        let mut link = Link::connect(&o.host, o.port, CONNECT.min(idle), cancel)?;
        let mut head = vec![op];
        head.extend(o.account.to_le_bytes());
        head.extend(o.user.to_le_bytes());
        head.extend((data.len() as u64).to_le_bytes());
        link.write_all(&head, idle)?;
        for chunk in data.chunks(1 << 20) {
            link.write_all(chunk, idle)?;
        }
        Ok(Self(link, idle))
    }

    fn take(&mut self, size: usize) -> Result<Vec<u8>> {
        let mut out = vec![0; size];
        let mut got = 0;
        while got < size {
            match self.0.read(&mut out[got..], self.1, || {})? {
                0 => return Err(Error::corrupt("PS5 cắt kết nối giữa chừng: trình giải mã save đã dừng? Nạp lại rồi thử lại.")),
                n => got += n,
            }
        }
        Ok(out)
    }

    fn number(&mut self, size: usize) -> Result<u64> {
        Ok(self.take(size)?.iter().rev().fold(0, |n, b| n << 8 | u64::from(*b)))
    }

    fn message(&mut self) -> Result<String> {
        let size = usize::try_from(self.number(4)?).unwrap_or(MAX_MESSAGE).min(MAX_MESSAGE);
        Ok(String::from_utf8_lossy(&self.take(size)?).into_owned())
    }

    fn accepted(&mut self) -> Result<()> {
        if self.number(1)? == 1 { Ok(()) } else { Err(Error::invalid(format!("PS5 báo lỗi: {}", self.message()?))) }
    }
}

pub(super) fn ping(o: &Options, cancel: &CancelToken) -> Result<String> {
    let mut s = Session::open(o, 0xFE, &[], Duration::from_secs(5), cancel)?;
    s.accepted()?;
    s.message()
}

pub(super) fn decrypt(o: &Options, image: &[u8], cancel: &CancelToken) -> Result<Files> {
    let mut s = Session::open(o, 1, image, WORK, cancel)?;
    s.accepted()?;
    let size = usize::try_from(s.number(8)?).ok().filter(|n| *n as u64 <= MAX_ZIP).ok_or_else(|| Error::corrupt("PS5 báo kích thước vô lý."))?;
    let files = unzip(&s.take(size)?)?;
    Ok(files.into_iter().map(|(rel, data)| (rel.strip_prefix("save/").map(str::to_owned).unwrap_or(rel), data)).collect())
}

pub(super) fn install(o: &Options, files: &Files, cancel: &CancelToken) -> Result<String> {
    let mut s = Session::open(o, 3, &zip_files(files, "", false)?, WORK, cancel)?;
    s.accepted()?;
    s.message()
}
