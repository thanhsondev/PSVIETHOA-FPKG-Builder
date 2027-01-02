//! Đo máy: CPU, nhiệt độ, tốc độ từng ổ. Chỉ đọc, không cần quyền quản trị.
//!
//! Bộ đếm PDH cho tải; `IOCTL_STORAGE_QUERY_PROPERTY` cho tên và nhiệt độ ổ. Đo không được thì bỏ trống, không báo lỗi:
//! đây là phần phụ, không cản việc gì.
#![expect(unsafe_code, reason = "thư viện chuẩn không có bộ đếm hiệu năng và thông tin ổ đĩa")]

use std::{
    collections::BTreeMap,
    ffi::c_void,
    fs::{File, OpenOptions},
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, RawHandle},
    },
    ptr::{null, null_mut},
};

use windows_sys::{
    Win32::System::{
        IO::DeviceIoControl,
        Ioctl::IOCTL_STORAGE_QUERY_PROPERTY,
        Performance::{
            PDH_FMT_COUNTERVALUE_ITEM_W, PDH_FMT_DOUBLE, PDH_HCOUNTER, PDH_HQUERY, PDH_MORE_DATA, PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData,
            PdhGetFormattedCounterArrayW, PdhOpenQueryW,
        },
        Registry::{HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ, RegGetValueW},
    },
    core::PCWSTR,
};

/// Không chặn ở 100%: CPU tăng xung có thể vượt.
const NO_CAP: u32 = 0x8000;
const DEVICE: i32 = 0;
const SEEK_PENALTY: i32 = 7;
const TEMPERATURE: i32 = 52;
/// Tên và nhiệt độ đổi chậm, hỏi thưa hơn tải.
const TEMPERATURE_EVERY: u32 = 3;

#[derive(Debug, Clone, Default, PartialEq)]
pub struct Disk {
    pub number: u32,
    /// "C: D:".
    pub letters: String,
    pub model: String,
    /// `NVMe`, USB, SSD, HDD, hoặc rỗng.
    pub kind: &'static str,
    /// Byte mỗi giây.
    pub read: f64,
    pub write: f64,
    /// Phần trăm thời gian bận.
    pub busy: f64,
    pub temperature: Option<i16>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct Sample {
    pub cpu: f64,
    pub cpu_temperature: Option<i32>,
    pub disks: Vec<Disk>,
}

pub struct Monitor {
    query: PDH_HQUERY,
    cpu: PDH_HCOUNTER,
    read: PDH_HCOUNTER,
    write: PDH_HCOUNTER,
    idle: PDH_HCOUNTER,
    thermal: PDH_HCOUNTER,
    asus: Option<File>,
    known: BTreeMap<u32, (String, &'static str, Option<i16>)>,
    rounds: u32,
}

// SAFETY: các con trỏ chỉ là mã số của PDH, dùng được từ mọi luồng miễn là không cùng lúc; `&mut self` giữ điều đó.
unsafe impl Send for Monitor {}

impl Drop for Monitor {
    fn drop(&mut self) {
        // SAFETY: `query` do `PdhOpenQueryW` cấp và chỉ đóng ở đây.
        unsafe { PdhCloseQuery(self.query) };
    }
}

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

fn counter(query: PDH_HQUERY, path: &str) -> PDH_HCOUNTER {
    let (path, mut counter) = (wide(path), null_mut());
    // SAFETY: `path` kết thúc bằng 0 và sống qua lời gọi. Hỏng thì `counter` vẫn rỗng.
    unsafe { PdhAddEnglishCounterW(query, path.as_ptr(), 0, &raw mut counter) };
    counter
}

/// Tên CPU, ví dụ "13th Gen Intel Core i9-13980HX".
#[must_use]
pub fn cpu_name() -> Option<String> {
    let (key, value) = (wide(r"HARDWARE\DESCRIPTION\System\CentralProcessor\0"), wide("ProcessorNameString"));
    let mut text = [0u16; 128];
    let mut size = 256;
    // SAFETY: hai chuỗi kết thúc bằng 0; `size` là số byte của `text`.
    let status = unsafe { RegGetValueW(HKEY_LOCAL_MACHINE, key.as_ptr(), value.as_ptr(), RRF_RT_REG_SZ, null_mut(), text.as_mut_ptr().cast(), &raw mut size) };
    let name = String::from_utf16_lossy(&text[..text.iter().position(|c| *c == 0)?]);
    (status == 0 && !name.trim().is_empty()).then(|| name.replace("(R)", "").replace("(TM)", "").split_whitespace().collect::<Vec<_>>().join(" "))
}

impl Monitor {
    /// `None` khi máy không có bộ đếm.
    #[must_use]
    pub fn open() -> Option<Self> {
        let mut query = null_mut();
        // SAFETY: không có nguồn dữ liệu riêng; `query` nhận mã số mới.
        if unsafe { PdhOpenQueryW(null(), 0, &raw mut query) } != 0 {
            return None;
        }
        let mut cpu = counter(query, r"\Processor Information(_Total)\% Processor Utility");
        if cpu.is_null() {
            cpu = counter(query, r"\Processor(_Total)\% Processor Time");
        }
        let monitor = Self {
            query,
            cpu,
            read: counter(query, r"\PhysicalDisk(*)\Disk Read Bytes/sec"),
            write: counter(query, r"\PhysicalDisk(*)\Disk Write Bytes/sec"),
            idle: counter(query, r"\PhysicalDisk(*)\% Idle Time"),
            thermal: counter(query, r"\Thermal Zone Information(*)\Temperature"),
            asus: open_device(r"\\.\ATKACPI"),
            known: BTreeMap::new(),
            rounds: 0,
        };
        // SAFETY: `query` còn mở. Tốc độ cần hai lần đo, đây là lần đầu.
        unsafe { PdhCollectQueryData(monitor.query) };
        Some(monitor)
    }

    /// Đo một lượt; gọi cách nhau khoảng một giây.
    pub fn sample(&mut self) -> Option<Sample> {
        // SAFETY: `query` còn mở tới khi `self` bị huỷ.
        if unsafe { PdhCollectQueryData(self.query) } != 0 {
            return None;
        }
        let by_disk = |counter| values(counter).into_iter().filter_map(|(name, value)| parse_disk(&name).map(|(n, letters)| (n, (letters, value)))).collect::<BTreeMap<_, _>>();
        let (read, write, idle) = (by_disk(self.read), by_disk(self.write), by_disk(self.idle));
        for number in read.keys() {
            let renew = self.rounds.is_multiple_of(TEMPERATURE_EVERY);
            let known = self.known.entry(*number).or_insert_with(|| {
                let (model, kind) = identify(*number);
                (model, kind, None)
            });
            if renew {
                known.2 = temperature(*number);
            }
        }
        self.rounds = self.rounds.wrapping_add(1);
        let disks = read.into_iter().map(|(number, (letters, read))| {
            let (model, kind, temperature) = self.known.get(&number).cloned().unwrap_or_default();
            let busy = idle.get(&number).map_or(0.0, |i| (100.0 - i.1).clamp(0.0, 100.0));
            Disk { number, letters, model, kind, read: read.max(0.0), write: write.get(&number).map_or(0.0, |w| w.1.max(0.0)), busy, temperature }
        });
        let disks = disks.collect();
        let cpu = values(self.cpu).first().map_or(0.0, |v| v.1.clamp(0.0, 100.0));
        Some(Sample { cpu, cpu_temperature: self.cpu_temperature(), disks })
    }

    fn cpu_temperature(&self) -> Option<i32> {
        if let Some(asus) = &self.asus {
            // "DSTS" (đọc trạng thái), 8 byte tham số, thiết bị 0x00120094 = nhiệt độ CPU.
            let mut ask = [0; 16];
            for (at, part) in [0x5354_5344_u32, 8, 0x0012_0094].into_iter().enumerate() {
                ask[at * 4..at * 4 + 4].copy_from_slice(&part.to_le_bytes());
            }
            let raw = control(asus.as_raw_handle(), 0x0022_240C, &ask, 16)?;
            let value = i32::from_le_bytes(raw.get(..4)?.try_into().ok()?) - 0x1_0000;
            return Some(value).filter(|t| (6..125).contains(t));
        }
        let hottest = values(self.thermal).into_iter().map(|z| z.1 - 273.15).filter(|c| *c > 5.0 && *c < 125.0).fold(f64::NAN, f64::max);
        #[expect(clippy::cast_possible_truncation, reason = "đã chặn dưới 125")]
        hottest.is_finite().then_some(hottest.round() as i32)
    }
}

/// Tên và trị của mọi phần trong một bộ đếm.
fn values(counter: PDH_HCOUNTER) -> Vec<(String, f64)> {
    let mut found = Vec::new();
    if counter.is_null() {
        return found;
    }
    let (mut size, mut count) = (0, 0);
    let format = PDH_FMT_DOUBLE | NO_CAP;
    // SAFETY: lần đầu chỉ hỏi cỡ, không ghi vào đâu.
    if unsafe { PdhGetFormattedCounterArrayW(counter, format, &raw mut size, &raw mut count, null_mut()) } != PDH_MORE_DATA {
        return found;
    }
    // Vùng nhớ chứa các mục rồi tới chữ của chúng, nên cấp theo mục cho đúng canh lề.
    let mut items = vec![PDH_FMT_COUNTERVALUE_ITEM_W::default(); (size as usize).div_ceil(size_of::<PDH_FMT_COUNTERVALUE_ITEM_W>())];
    // SAFETY: `items` có ít nhất `size` byte.
    if unsafe { PdhGetFormattedCounterArrayW(counter, format, &raw mut size, &raw mut count, items.as_mut_ptr()) } != 0 {
        return found;
    }
    for item in items.iter().take(count as usize).filter(|i| i.FmtValue.CStatus <= 1 && !i.szName.is_null()) {
        // SAFETY: đã xin dạng số thực nên phần này của union có nghĩa; tên nằm trong `items` và kết thúc bằng 0.
        found.push(unsafe { (text(item.szName), item.FmtValue.Anonymous.doubleValue) });
    }
    found
}

/// # Safety
/// `at` phải trỏ tới chuỗi UTF-16 kết thúc bằng 0.
unsafe fn text(at: PCWSTR) -> String {
    let mut length = 0;
    // SAFETY: người gọi bảo đảm có số 0 ở cuối.
    while unsafe { *at.add(length) } != 0 {
        length += 1;
    }
    // SAFETY: `length` phần tử đầu vừa được đọc.
    String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(at, length) })
}

/// Tên phần của ổ dạng "0 C:" hoặc "1 D: E:"; "_Total" thì bỏ.
fn parse_disk(name: &str) -> Option<(u32, String)> {
    let (number, letters) = name.split_once(' ').unwrap_or((name, ""));
    Some((number.parse().ok()?, letters.trim().to_owned()))
}

/// Mở không xin quyền gì: chỉ hỏi được thông tin.
fn open_device(path: &str) -> Option<File> {
    OpenOptions::new().access_mode(0).share_mode(3).open(path).ok()
}

fn control(device: RawHandle, code: u32, ask: &[u8], room: usize) -> Option<Vec<u8>> {
    let (mut answer, mut got) = (vec![0u8; room], 0);
    let (ask_size, room) = (u32::try_from(ask.len()).ok()?, u32::try_from(room).ok()?);
    // SAFETY: hai vùng nhớ còn sống và đúng cỡ đã khai.
    let ok = unsafe { DeviceIoControl(device, code, ask.as_ptr().cast::<c_void>(), ask_size, answer.as_mut_ptr().cast(), room, &raw mut got, null_mut()) };
    answer.truncate(got as usize);
    (ok != 0).then_some(answer)
}

fn property(disk: u32, id: i32) -> Option<Vec<u8>> {
    let device = open_device(&format!(r"\\.\PhysicalDrive{disk}"))?;
    let mut ask = [0; 12];
    ask[..4].copy_from_slice(&id.to_le_bytes());
    control(device.as_raw_handle(), IOCTL_STORAGE_QUERY_PROPERTY, &ask, 1024)
}

fn number<const N: usize>(raw: &[u8], at: usize) -> Option<[u8; N]> {
    raw.get(at..at + N)?.try_into().ok()
}

fn identify(disk: u32) -> (String, &'static str) {
    let device = property(disk, DEVICE).unwrap_or_default();
    let model = number(&device, 16).map(|raw| u32::from_le_bytes(raw) as usize).filter(|at| *at > 0).and_then(|at| device.get(at..)).map(|raw| {
        let end = raw.iter().position(|b| *b == 0).unwrap_or(raw.len());
        String::from_utf8_lossy(&raw[..end]).trim().to_owned()
    });
    let bus = number(&device, 28).map_or(0, u32::from_le_bytes);
    let spins = property(disk, SEEK_PENALTY).and_then(|raw| raw.get(8).map(|b| *b != 0));
    let kind = match (bus, spins) {
        (17, _) => "NVMe",
        (7, _) => "USB",
        (_, Some(true)) => "HDD",
        (_, Some(false)) => "SSD",
        _ => "",
    };
    (model.filter(|m| !m.is_empty()).unwrap_or_else(|| format!("Ổ {disk}")), kind)
}

fn temperature(disk: u32) -> Option<i16> {
    let raw = property(disk, TEMPERATURE)?;
    let sensors = u16::from_le_bytes(number(&raw, 12)?);
    let value = i16::from_le_bytes(number(&raw, 26)?);
    (sensors > 0 && (1..150).contains(&value)).then_some(value)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn disk_names_are_split() {
        assert_eq!(parse_disk("0 C: D:"), Some((0, "C: D:".to_owned())));
        assert_eq!(parse_disk("3"), Some((3, String::new())));
        assert_eq!(parse_disk("_Total"), None);
    }

    #[test]
    fn this_machine_can_be_measured() {
        let Some(mut monitor) = Monitor::open() else { return };
        std::thread::sleep(std::time::Duration::from_millis(300));
        let sample = monitor.sample().expect("đo");
        println!("{:?}\n{sample:#?}", cpu_name());
        assert!((0.0..=100.0).contains(&sample.cpu));
        assert!(!sample.disks.is_empty() && sample.disks.iter().all(|d| !d.model.is_empty()));
    }
}
