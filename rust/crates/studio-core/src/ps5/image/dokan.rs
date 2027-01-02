//! Gắn ảnh thành ổ ảo chỉ đọc qua Dokan 2, để đóng gói thẳng từ ảnh mà không phải giải ra. `dokan2.dll` được nạp lúc cần:
//! máy không có Dokan thì mọi thứ khác vẫn chạy. Ở đây không bao giờ cài hay bật driver.
#![expect(unsafe_code, reason = "Dokan là thư viện C: nạp hàm bằng tên và nhận lời gọi ngược từ nó")]

use std::{
    collections::HashMap,
    ffi::c_void,
    fmt, fs,
    panic::{AssertUnwindSafe, catch_unwind},
    path::{Path, PathBuf},
    ptr, slice,
    sync::{Arc, OnceLock},
    time::{Duration, Instant, SystemTime},
};

use windows_sys::Win32::{
    Foundation::{
        FILETIME, FreeLibrary, HMODULE, NTSTATUS, STATUS_ACCESS_DENIED, STATUS_FILE_IS_A_DIRECTORY, STATUS_INVALID_PARAMETER, STATUS_NOT_A_DIRECTORY, STATUS_OBJECT_NAME_COLLISION,
        STATUS_OBJECT_NAME_NOT_FOUND, STATUS_OBJECT_PATH_NOT_FOUND, STATUS_SUCCESS, STATUS_UNSUCCESSFUL,
    },
    Storage::FileSystem::{BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_ARCHIVE, FILE_ATTRIBUTE_DIRECTORY, GetLogicalDrives, WIN32_FIND_DATAW},
    System::LibraryLoader::{GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW},
};

use super::Image;
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{dir_has_entries, full_path, windows_name},
    job::CancelToken,
    text::fold_case,
};

/// Máy này gắn được ảnh hay không.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Driver {
    /// Không có `dokan2.dll`.
    Missing,
    /// Có thư viện (phiên bản kèm theo) nhưng driver không chạy.
    Stopped(String),
    /// Dùng được; phiên bản của thư viện.
    Ready(String),
}

impl fmt::Display for Driver {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Missing => f.write_str("máy chưa cài Dokan 2"),
            Self::Stopped(version) => write!(f, "Dokan {version} đã cài nhưng driver chưa chạy"),
            Self::Ready(version) => write!(f, "Dokan {version} sẵn sàng"),
        }
    }
}

/// Hỏi trạng thái Dokan. Chỉ hỏi: không cài, không bật gì.
#[must_use]
pub fn driver() -> Driver {
    let Some(api) = Api::get() else { return Driver::Missing };
    // SAFETY: hai hàm không nhận tham số, đúng chữ ký trong dokan.h.
    let (library, driver) = unsafe { ((api.version)(), (api.driver_version)()) };
    let text = format!("{}.{}.{}", library / 100, library / 10 % 10, library % 10);
    // Driver trả số hiệu giao diện (0x190), không phải phiên bản; 0 là không hỏi được driver.
    if library / 100 == 2 && driver != 0 { Driver::Ready(text) } else { Driver::Stopped(text) }
}

const API_VERSION: u16 = 200;
const WRITE_PROTECT: u32 = 8;
const REMOVABLE: u32 = 0x20;
const REQUEST_TIMEOUT_MS: u32 = 120_000;
const SECTOR: u32 = 512;
const UNIT: u32 = 4096;
const MOUNT_WAIT: Duration = Duration::from_secs(30);

/// `DOKAN_OPTIONS` của Dokan 2.
#[repr(C)]
struct Options {
    version: u16,
    single_thread: u8,
    options: u32,
    context: u64,
    mount_point: *const u16,
    unc_name: *const u16,
    timeout: u32,
    unit: u32,
    sector: u32,
    security_len: u32,
    security: [u8; 16384],
}

/// `DOKAN_FILE_INFO`.
#[repr(C)]
struct FileInfo {
    context: u64,
    dokan_context: u64,
    options: *const Options,
    processing: *mut c_void,
    process: u32,
    is_directory: u8,
    delete_pending: u8,
    paging: u8,
    synchronous: u8,
    nocache: u8,
    append: u8,
}

type Unused = Option<unsafe extern "system" fn()>;
type Fill = unsafe extern "system" fn(*mut WIN32_FIND_DATAW, *mut FileInfo) -> i32;

/// `DOKAN_OPERATIONS`: đúng thứ tự trong dokan.h. Hàm để trống thì thư viện trả "chưa làm".
#[repr(C)]
struct Operations {
    create: unsafe extern "system" fn(*const u16, *mut c_void, u32, u32, u32, u32, u32, *mut FileInfo) -> NTSTATUS,
    cleanup: Unused,
    close: Unused,
    read: unsafe extern "system" fn(*const u16, *mut u8, u32, *mut u32, i64, *mut FileInfo) -> NTSTATUS,
    write: Unused,
    flush: Unused,
    information: unsafe extern "system" fn(*const u16, *mut BY_HANDLE_FILE_INFORMATION, *mut FileInfo) -> NTSTATUS,
    find: unsafe extern "system" fn(*const u16, Fill, *mut FileInfo) -> NTSTATUS,
    /// Tìm theo mẫu, đổi thuộc tính, giờ, xoá, đổi tên, đổi cỡ, khoá vùng.
    changes: [Unused; 10],
    free_space: unsafe extern "system" fn(*mut u64, *mut u64, *mut u64, *mut FileInfo) -> NTSTATUS,
    volume: unsafe extern "system" fn(*mut u16, u32, *mut u32, *mut u32, *mut u32, *mut u16, u32, *mut FileInfo) -> NTSTATUS,
    /// Báo đã gắn, báo đã gỡ, quyền truy cập, luồng phụ.
    rest: [Unused; 5],
}

static OPERATIONS: Operations =
    Operations { create, cleanup: None, close: None, read, write: None, flush: None, information, find, changes: [None; 10], free_space, volume, rest: [None; 5] };

struct Api {
    create: unsafe extern "system" fn(*mut Options, *const Operations, *mut *mut c_void) -> i32,
    running: unsafe extern "system" fn(*mut c_void) -> i32,
    close: unsafe extern "system" fn(*mut c_void),
    remove: unsafe extern "system" fn(*const u16) -> i32,
    version: unsafe extern "system" fn() -> u32,
    driver_version: unsafe extern "system" fn() -> u32,
}

impl Api {
    /// Nạp một lần cho cả tiến trình. Chưa có thì lần sau hỏi lại: người dùng có thể vừa cài xong.
    fn get() -> Option<&'static Self> {
        static API: OnceLock<Api> = OnceLock::new();
        if let Some(api) = API.get() {
            return Some(api);
        }
        let (api, init) = Self::load()?;
        Some(API.get_or_init(|| {
            // SAFETY: DokanInit không nhận tham số; `get_or_init` bảo đảm chỉ gọi một lần trong tiến trình.
            unsafe { init() };
            api
        }))
    }

    fn load() -> Option<(Self, unsafe extern "system" fn())> {
        let name: Vec<u16> = "dokan2.dll\0".encode_utf16().collect();
        // SAFETY: tên kết thúc bằng NUL; chỉ tìm trong System32 nên không nạp nhầm tệp nằm cạnh chương trình.
        let library = unsafe { LoadLibraryExW(name.as_ptr(), ptr::null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32) };
        if library.is_null() {
            return None;
        }
        // SAFETY: tên hàm và chữ ký lấy từ dokan.h của Dokan 2; thư viện được giữ trong bộ nhớ tới khi tiến trình thoát.
        let api = unsafe {
            (|| {
                let api = Self {
                    create: symbol(library, c"DokanCreateFileSystem")?,
                    running: symbol(library, c"DokanIsFileSystemRunning")?,
                    close: symbol(library, c"DokanCloseHandle")?,
                    remove: symbol(library, c"DokanRemoveMountPoint")?,
                    version: symbol(library, c"DokanVersion")?,
                    driver_version: symbol(library, c"DokanDriverVersion")?,
                };
                Some((api, symbol(library, c"DokanInit")?))
            })()
        };
        if api.is_none() {
            // SAFETY: thư viện vừa nạp ở trên, chưa hàm nào của nó được giữ lại.
            unsafe { FreeLibrary(library) };
        }
        api
    }
}

/// # Safety
/// `F` phải là con trỏ hàm `extern "system"` đúng chữ ký của `name`.
unsafe fn symbol<F: Copy>(library: HMODULE, name: &std::ffi::CStr) -> Option<F> {
    const { assert!(size_of::<F>() == size_of::<unsafe extern "system" fn() -> isize>()) };
    // SAFETY: `library` còn được nạp, `name` kết thúc bằng NUL.
    let found = unsafe { GetProcAddress(library, name.as_ptr().cast()) }?;
    // SAFETY: cùng cỡ (kiểm lúc biên dịch), nơi gọi bảo đảm đúng chữ ký.
    Some(unsafe { std::mem::transmute_copy(&found) })
}

/// Một mục trên ổ ảo.
struct Node {
    name: Vec<u16>,
    dir: bool,
    size: u64,
    modified: FILETIME,
    /// Vị trí trong [`Image::entries`]; thư mục gốc và thư mục bọc thì không có.
    entry: Option<usize>,
    children: Vec<usize>,
}

/// Cây tên của ổ ảo. Nút 0 là gốc ổ, nút 1 là thư mục bọc.
struct Files {
    image: Arc<Image>,
    nodes: Vec<Node>,
    /// Đường dẫn chữ thường, dấu `/`, không có dấu đầu.
    index: HashMap<String, usize>,
    total: u64,
}

impl Files {
    fn new(image: Arc<Image>, folder: &str) -> Result<Self> {
        let node = |name: &str, dir, size, modified, entry| Node { name: name.encode_utf16().collect(), dir, size, modified, entry, children: Vec::new() };
        let now = filetime(fs::metadata(&image.path).and_then(|m| m.modified()).ok());
        let mut nodes = vec![node("", true, 0, now, None), node(folder, true, 0, now, None)];
        nodes[0].children.push(1);
        let top = fold_case(folder);
        let mut index = HashMap::from([(String::new(), 0), (top.clone(), 1)]);
        let mut total = 0u64;
        for (i, e) in image.entries.iter().enumerate() {
            let (dir, name) = e.path.rsplit_once('/').unwrap_or(("", &e.path));
            if name.encode_utf16().count() >= 260 {
                return Err(Error::invalid(format!("tên quá dài: {}", e.path)));
            }
            let key = |rel: &str| if rel.is_empty() { top.clone() } else { format!("{top}/{}", fold_case(rel)) };
            let parent = *index.get(&key(dir)).ok_or_else(|| Error::corrupt(format!("{} không có thư mục cha", e.path)))?;
            let new = nodes.len();
            nodes.push(node(name, e.is_dir(), e.size, e.modified.map_or(now, |m| filetime(Some(m))), Some(i)));
            nodes[parent].children.push(new);
            index.insert(key(&e.path), new);
            total = total.saturating_add(e.size.next_multiple_of(u64::from(UNIT)));
        }
        Ok(Self { image, nodes, index, total })
    }

    /// `\Thư mục\Tệp` như Dokan đưa. `Err`: mã lỗi đúng kiểu Windows (thiếu tệp hay thiếu cả thư mục cha).
    fn find(&self, name: &str) -> std::result::Result<usize, NTSTATUS> {
        let key = fold_case(&name.trim_matches('\\').replace('\\', "/"));
        if let Some(i) = self.index.get(&key) {
            return Ok(*i);
        }
        let parent = key.rsplit_once('/').map_or("", |(dir, _)| dir);
        Err(if self.index.get(parent).is_some_and(|i| self.nodes[*i].dir) { STATUS_OBJECT_NAME_NOT_FOUND } else { STATUS_OBJECT_PATH_NOT_FOUND })
    }

    /// Nút đã gắn vào lượt mở này, không thì tìm theo tên.
    fn node(&self, name: *const u16, info: &FileInfo) -> std::result::Result<(usize, &Node), NTSTATUS> {
        let i = match usize::try_from(info.context).unwrap_or(0).checked_sub(1) {
            Some(i) => i,
            None => self.find(&text(name))?,
        };
        self.nodes.get(i).map(|n| (i, n)).ok_or(STATUS_INVALID_PARAMETER)
    }
}

fn filetime(time: Option<SystemTime>) -> FILETIME {
    /// Từ 1601 tới 1970, đơn vị 100 ns.
    const UNIX: u128 = 116_444_736_000_000_000;
    let unix = time.and_then(|t| t.duration_since(SystemTime::UNIX_EPOCH).ok()).unwrap_or_default();
    let ticks = u64::try_from(unix.as_nanos() / 100 + UNIX).unwrap_or(0);
    let (high, low) = halves(ticks);
    FILETIME { dwLowDateTime: low, dwHighDateTime: high }
}

fn halves(n: u64) -> (u32, u32) {
    let [a, b, c, d, e, f, g, h] = n.to_be_bytes();
    (u32::from_be_bytes([a, b, c, d]), u32::from_be_bytes([e, f, g, h]))
}

fn text(name: *const u16) -> String {
    if name.is_null() {
        return String::new();
    }
    // SAFETY: Dokan luôn đưa chuỗi UTF-16 kết thúc bằng NUL, còn sống suốt lời gọi ngược.
    let wide = unsafe {
        let len = (0..).take_while(|i| *name.add(*i) != 0).count();
        slice::from_raw_parts(name, len)
    };
    String::from_utf16_lossy(wide)
}

fn attributes(node: &Node) -> u32 {
    if node.dir { FILE_ATTRIBUTE_DIRECTORY } else { FILE_ATTRIBUTE_ARCHIVE }
}

/// Phần chung của mọi lời gọi ngược: lấy hệ tệp, đổi lỗi ra mã, chặn panic (không được để panic chui qua mã C).
fn answer(info: *mut FileInfo, work: impl FnOnce(&Files, &mut FileInfo) -> std::result::Result<(), NTSTATUS>) -> NTSTATUS {
    // SAFETY: Dokan đưa `info` và `options` hợp lệ, `info` chỉ do lời gọi này dùng. `context` là `Files` do `Mount` giữ, chỉ bị
    // huỷ sau khi DokanCloseHandle đã chờ mọi lời gọi ngược xong; `Files` chỉ được đọc nên nhiều luồng dùng chung được.
    let parts = unsafe {
        info.as_mut().and_then(|info| {
            let files = (info.options.as_ref()?.context as *const Files).as_ref()?;
            Some((files, info))
        })
    };
    let Some((files, info)) = parts else { return STATUS_INVALID_PARAMETER };
    match catch_unwind(AssertUnwindSafe(|| work(files, info))) {
        Ok(Ok(())) => STATUS_SUCCESS,
        Ok(Err(status)) => status,
        Err(_) => STATUS_UNSUCCESSFUL,
    }
}

unsafe extern "system" fn create(name: *const u16, _: *mut c_void, _: u32, _: u32, _: u32, disposition: u32, options: u32, info: *mut FileInfo) -> NTSTATUS {
    const OPEN: u32 = 1;
    const CREATE: u32 = 2;
    const OPEN_IF: u32 = 3;
    const DIRECTORY_FILE: u32 = 1;
    const NON_DIRECTORY_FILE: u32 = 0x40;
    answer(info, |files, info| {
        let found = files.find(&text(name));
        let i = match (disposition, found) {
            (OPEN | OPEN_IF, Ok(i)) => i,
            (OPEN, Err(status)) => return Err(status),
            (CREATE, Ok(_)) => return Err(STATUS_OBJECT_NAME_COLLISION),
            _ => return Err(STATUS_ACCESS_DENIED),
        };
        let dir = files.nodes[i].dir;
        if dir && options & NON_DIRECTORY_FILE != 0 {
            return Err(STATUS_FILE_IS_A_DIRECTORY);
        }
        if !dir && options & DIRECTORY_FILE != 0 {
            return Err(STATUS_NOT_A_DIRECTORY);
        }
        info.is_directory = u8::from(dir);
        info.context = i as u64 + 1;
        Ok(())
    })
}

unsafe extern "system" fn read(name: *const u16, out: *mut u8, len: u32, done: *mut u32, offset: i64, info: *mut FileInfo) -> NTSTATUS {
    answer(info, |files, info| {
        let (_, node) = files.node(name, info)?;
        let entry = node.entry.filter(|_| !node.dir).ok_or(STATUS_FILE_IS_A_DIRECTORY)?;
        let at = u64::try_from(offset).map_err(|_| STATUS_INVALID_PARAMETER)?;
        let n = u32::try_from(node.size.saturating_sub(at)).unwrap_or(u32::MAX).min(len);
        if n > 0 {
            // SAFETY: Dokan đưa bộ đệm riêng của yêu cầu này, dài ít nhất `len` ≥ `n` byte.
            let out = unsafe { slice::from_raw_parts_mut(out, n as usize) };
            files.image.read_at(&files.image.entries[entry], at, out).map_err(|_| STATUS_UNSUCCESSFUL)?;
        }
        // SAFETY: con trỏ kết quả do Dokan đưa, ghi được.
        unsafe { done.write(n) };
        Ok(())
    })
}

unsafe extern "system" fn information(name: *const u16, out: *mut BY_HANDLE_FILE_INFORMATION, info: *mut FileInfo) -> NTSTATUS {
    answer(info, |files, info| {
        let (i, node) = files.node(name, info)?;
        let ((high, low), (index_high, index_low)) = (halves(node.size), halves(i as u64 + 1));
        let found = BY_HANDLE_FILE_INFORMATION {
            dwFileAttributes: attributes(node),
            ftCreationTime: node.modified,
            ftLastAccessTime: node.modified,
            ftLastWriteTime: node.modified,
            dwVolumeSerialNumber: SERIAL,
            nFileSizeHigh: high,
            nFileSizeLow: low,
            nNumberOfLinks: 1,
            nFileIndexHigh: index_high,
            nFileIndexLow: index_low,
        };
        // SAFETY: con trỏ kết quả do Dokan đưa, ghi được.
        unsafe { out.write(found) };
        Ok(())
    })
}

unsafe extern "system" fn find(name: *const u16, fill: Fill, info: *mut FileInfo) -> NTSTATUS {
    let raw = info;
    answer(info, |files, info| {
        let (i, node) = files.node(name, info)?;
        if !node.dir {
            return Err(STATUS_NOT_A_DIRECTORY);
        }
        let dots = [".", ".."].map(|name| (name.encode_utf16().collect::<Vec<_>>(), node));
        let dots = dots.iter().filter(|_| i != 0).map(|(name, node)| (name, *node));
        for (name, node) in dots.chain(node.children.iter().map(|c| (&files.nodes[*c].name, &files.nodes[*c]))) {
            let (high, low) = halves(node.size);
            let mut found = WIN32_FIND_DATAW {
                dwFileAttributes: attributes(node),
                ftCreationTime: node.modified,
                ftLastAccessTime: node.modified,
                ftLastWriteTime: node.modified,
                nFileSizeHigh: high,
                nFileSizeLow: low,
                ..Default::default()
            };
            // Tên đã được chặn dưới 260 ký tự, còn chỗ cho NUL.
            found.cFileName[..name.len()].copy_from_slice(name);
            // SAFETY: `fill` và `raw` do Dokan đưa cho chính lời gọi này; `found` sống qua lời gọi và được chép lại ngay.
            unsafe { fill(&raw mut found, raw) };
        }
        Ok(())
    })
}

unsafe extern "system" fn free_space(available: *mut u64, total: *mut u64, free: *mut u64, info: *mut FileInfo) -> NTSTATUS {
    answer(info, |files, _| {
        for (out, value) in [(available, 0), (total, files.total), (free, 0)] {
            // SAFETY: con trỏ do Dokan đưa: NULL (`as_mut` bỏ qua) hoặc ghi được, không trùng nhau.
            if let Some(out) = unsafe { out.as_mut() } {
                *out = value;
            }
        }
        Ok(())
    })
}

const SERIAL: u32 = 0x5053_5648;

unsafe extern "system" fn volume(
    name: *mut u16,
    name_len: u32,
    serial: *mut u32,
    longest: *mut u32,
    flags: *mut u32,
    system: *mut u16,
    system_len: u32,
    info: *mut FileInfo,
) -> NTSTATUS {
    /// Giữ hoa thường, tên Unicode, chỉ đọc.
    const FLAGS: u32 = 2 | 4 | 0x8_0000;
    answer(info, |files, _| {
        let label: String = files.image.label.clone().unwrap_or_else(|| "PS5 GAME".to_owned()).chars().take(32).collect();
        for (out, len, value) in [(name, name_len, label.as_str()), (system, system_len, "exFAT")] {
            let len = len as usize;
            if out.is_null() || len == 0 {
                continue;
            }
            // SAFETY: Dokan đưa bộ đệm dài `len` ký tự, không trùng nhau.
            let out = unsafe { slice::from_raw_parts_mut(out, len) };
            let mut wide: Vec<u16> = value.encode_utf16().take(len - 1).collect();
            wide.push(0);
            out[..wide.len()].copy_from_slice(&wide);
        }
        for (out, value) in [(serial, SERIAL), (longest, 255), (flags, FLAGS)] {
            // SAFETY: con trỏ do Dokan đưa: NULL (`as_mut` bỏ qua) hoặc ghi được.
            if let Some(out) = unsafe { out.as_mut() } {
                *out = value;
            }
        }
        Ok(())
    })
}

/// Ảnh đang gắn. Huỷ là gỡ ổ, và chờ mọi lượt đọc dở xong.
pub struct Mount {
    api: &'static Api,
    handle: *mut c_void,
    folder: PathBuf,
    /// Dokan giữ con trỏ tới bốn thứ này tới khi gỡ xong.
    _options: Box<Options>,
    _files: Arc<Files>,
    _point: Vec<u16>,
}

// SAFETY: `handle` là con trỏ mờ, Dokan cho gọi từ luồng bất kỳ; các vùng nhớ còn lại không ai sửa sau khi gắn.
unsafe impl Send for Mount {}
// SAFETY: từ `&Mount` chỉ đọc được `folder`.
unsafe impl Sync for Mount {}

impl Mount {
    /// Gắn vào `at` (thư mục rỗng trên ổ NTFS), hoặc vào chữ ổ trống từ Z ngược về D.
    ///
    /// # Errors
    /// Không có Dokan, driver từ chối, hết chữ ổ, ổ không hiện ra sau 30 giây, hoặc người dùng huỷ.
    pub fn new(image: Arc<Image>, at: Option<&Path>, cancel: &CancelToken) -> Result<Self> {
        cancel.check()?;
        let state = driver();
        let (Driver::Ready(_), Some(api)) = (&state, Api::get()) else { return Err(Error::invalid(state.to_string())) };
        image.check_names()?;
        // Bọc thêm một thư mục: nguồn là gốc ổ thì tên gói và các phép so đường dẫn đều khó. Tên thuần ASCII cho bộ SDK.
        let stem = image.path.file_stem().unwrap_or_default().to_string_lossy();
        let folder = if stem.is_ascii() && windows_name(&stem) == stem { stem.into_owned() } else { "game".to_owned() };
        let files = Arc::new(Files::new(image, &folder)?);
        let points = match at {
            Some(at) => {
                let at = full_path(at)?;
                if !at.is_dir() || dir_has_entries(&at)? {
                    return Err(Error::invalid(format!("{} phải là thư mục rỗng có sẵn.", at.display())));
                }
                vec![at]
            }
            None => free_letters(),
        };
        let mut mount = Self { api, handle: ptr::null_mut(), folder: PathBuf::new(), _options: Options::new(&files), _files: files, _point: Vec::new() };
        let mut last = Error::invalid("hết chữ ổ trống để gắn ảnh");
        for point in points {
            cancel.check()?;
            match mount.attach(&point) {
                Ok(()) => {
                    mount.folder = point.join(&folder);
                    mount.wait(cancel)?;
                    return Ok(mount);
                }
                Err(e) => last = e,
            }
        }
        Err(last)
    }

    fn attach(&mut self, point: &Path) -> Result<()> {
        use std::os::windows::ffi::OsStrExt as _;
        self._point = point.as_os_str().encode_wide().chain(Some(0)).collect();
        self._options.mount_point = self._point.as_ptr();
        // SAFETY: `_options`, `_point`, `_files` nằm trên heap và sống tới khi `Drop` gỡ ổ; OPERATIONS là hằng toàn cục; chưa có ổ
        // nào khác dùng các vùng này vì chỉ gắn lại khi lần trước thất bại.
        let code = unsafe { (self.api.create)(&raw mut *self._options, &raw const OPERATIONS, &raw mut self.handle) };
        if code == 0 {
            return Ok(());
        }
        self.handle = ptr::null_mut();
        let why = match code {
            -2 => "chữ ổ không hợp lệ",
            -3 => "không cài được driver",
            -4 => "driver không khởi động",
            -5 => "không gắn được vào chỗ này",
            -6 => "chỗ gắn không hợp lệ",
            -7 => "phiên bản Dokan không hợp",
            _ => "lỗi không rõ",
        };
        Err(Error::invalid(format!("Dokan không gắn được {}: {why} (mã {code})", point.display())))
    }

    /// Dokan trả về trước khi Windows thấy ổ.
    fn wait(&self, cancel: &CancelToken) -> Result<()> {
        let started = Instant::now();
        while !self.folder.is_dir() {
            cancel.check()?;
            // SAFETY: `handle` vừa được tạo, chưa đóng.
            let running = unsafe { (self.api.running)(self.handle) } != 0;
            if !running || started.elapsed() > MOUNT_WAIT {
                return fs::metadata(&self.folder).map(drop).at(&self.folder);
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        Ok(())
    }

    /// Thư mục game trên ổ ảo.
    #[must_use]
    pub fn folder(&self) -> &Path {
        &self.folder
    }
}

impl Drop for Mount {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            // SAFETY: `_point` kết thúc bằng NUL. `handle` do DokanCreateFileSystem trả về, chỉ đóng một lần ở đây; DokanCloseHandle
            // chờ mọi lời gọi ngược xong rồi mới trả về, nên các vùng nhớ chung chỉ bị giải phóng sau đó.
            unsafe {
                // Không gỡ được cũng vẫn phải đóng.
                (self.api.remove)(self._point.as_ptr());
                (self.api.close)(self.handle);
            }
            // Gắn vào thư mục thì Dokan để sót điểm nối trỏ vào ổ đã mất. Xoá điểm nối, trả lại thư mục rỗng như lúc đầu.
            if let Some(point) = self.folder.parent()
                && fs::symlink_metadata(point).is_ok_and(|m| m.is_symlink())
                && fs::remove_dir(point).is_ok()
            {
                let _ = fs::create_dir(point);
            }
        }
    }
}

impl Options {
    fn new(files: &Files) -> Box<Self> {
        Box::new(Self {
            version: API_VERSION,
            single_thread: 0,
            options: WRITE_PROTECT | REMOVABLE,
            context: ptr::from_ref(files).expose_provenance() as u64,
            mount_point: ptr::null(),
            unc_name: ptr::null(),
            timeout: REQUEST_TIMEOUT_MS,
            unit: UNIT,
            sector: SECTOR,
            security_len: 0,
            security: [0; 16384],
        })
    }
}

fn free_letters() -> Vec<PathBuf> {
    // SAFETY: hàm không nhận tham số nào.
    let used = unsafe { GetLogicalDrives() };
    ('D'..='Z').rev().filter(|c| used & (1 << (u32::from(*c) - u32::from('A'))) == 0).map(|c| PathBuf::from(format!("{c}:\\"))).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn structures_match_the_c_headers() {
        assert_eq!(size_of::<Options>(), 48 + 16384);
        assert_eq!((std::mem::offset_of!(Options, context), std::mem::offset_of!(Options, mount_point), std::mem::offset_of!(Options, timeout)), (8, 16, 32));
        assert_eq!((std::mem::offset_of!(FileInfo, process), std::mem::offset_of!(FileInfo, is_directory)), (32, 36));
        assert_eq!(size_of::<Operations>(), 25 * 8);
        assert_eq!((std::mem::offset_of!(Operations, free_space), std::mem::offset_of!(Operations, volume)), (18 * 8, 19 * 8));
    }

    #[test]
    fn times_count_from_1601() {
        let t = filetime(Some(SystemTime::UNIX_EPOCH + Duration::from_secs(1)));
        assert_eq!((u64::from(t.dwHighDateTime) << 32) + u64::from(t.dwLowDateTime), 116_444_736_010_000_000);
    }
}
