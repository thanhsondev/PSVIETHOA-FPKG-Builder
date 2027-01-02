//! Những gì nhớ giữa các lần mở: IP máy, thư mục xuất, lựa chọn của từng trang.

use std::{
    collections::{BTreeMap, BTreeSet},
    env, fs,
    path::PathBuf,
};

use serde::{Deserialize, Serialize};
use studio_core::fsutil::write_atomic;

/// Thiết lập đóng PS5, dùng chung cho trang Tạo gói và Hàng chờ.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
#[expect(clippy::struct_excessive_bools, reason = "mỗi cờ là một ô chọn")]
pub struct Ps5Tuning {
    pub level: i8,
    /// 0 = tất cả nhân.
    pub cores: usize,
    pub keep_fw: bool,
    pub keep_dlc_emulator: bool,
    pub drop_leftovers: bool,
    pub drop_ampr: bool,
    pub keep_empty_dirs: bool,
    /// Game không còn bảng PlayGo: chia `chunks` chunk; tắt: một chunk.
    pub playgo_fallback: bool,
    pub fill_chunks: bool,
    pub prescan: bool,
    pub clear_version_uri: bool,
    pub clear_attribute3: bool,
    pub keep_awake: bool,
    /// Cách đọc nguồn là ảnh: 0 tự động, 1 gắn ổ ảo, 2 giải nén.
    pub image: u8,
    /// Chia chunk theo `languages` thay cho bảng gốc.
    pub by_language: bool,
    /// Dùng `sdk` thay cho SDK của game.
    pub override_sdk: bool,
    /// Khôi phục sce_sys từ máy chủ của Sony. Mặc định tắt vì phải ra mạng.
    pub restore: bool,
    pub overwrite: bool,
    /// Đọc lại cả gói sau khi tạo.
    pub verify: bool,
    pub sha256: bool,
    /// Số chunk PlayGo khi game không còn bảng gốc.
    pub chunks: usize,
    /// Các ngôn ngữ của `by_language`; rỗng là mọi ngôn ngữ.
    pub languages: Vec<String>,
    /// Thế hệ SDK khi `override_sdk` bật: 9 là 9.00.
    pub sdk_major: u8,
    /// Giữ dự án GP5 và tệp trung gian.
    pub keep_work: bool,
    pub temp: String,
}

impl Default for Ps5Tuning {
    fn default() -> Self {
        Self {
            level: studio_core::ps5::fpkg::DEFAULT_LEVEL,
            cores: 0,
            keep_fw: false,
            keep_dlc_emulator: true,
            drop_leftovers: true,
            drop_ampr: true,
            keep_empty_dirs: true,
            playgo_fallback: true,
            fill_chunks: true,
            prescan: true,
            clear_version_uri: true,
            clear_attribute3: false,
            keep_awake: true,
            image: 0,
            by_language: false,
            override_sdk: false,
            restore: false,
            overwrite: false,
            verify: false,
            sha256: false,
            chunks: 100,
            languages: Vec::new(),
            sdk_major: 9,
            keep_work: false,
            temp: String::new(),
        }
    }
}

/// Thiết lập ZSTD, dùng chung cho các trang ZSTD.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct ZstdTuning {
    pub level: u8,
    pub threads: usize,
    pub verify: bool,
    pub keep_runtime: bool,
}

impl Default for ZstdTuning {
    fn default() -> Self {
        Self { level: studio_core::ps5::ampr::DEFAULT_LEVEL, threads: 0, verify: false, keep_runtime: false }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub host: String,
    pub ftp_port: u16,
    /// Trang mở lần cuối.
    pub page: String,
    /// Số việc nén chạy cùng lúc.
    pub parallel: usize,
    /// Thư mục xuất gần nhất của từng trang.
    pub outputs: BTreeMap<String, String>,
    /// Trang ghi thẳng vào thư mục đã chọn, không tự tạo thư mục con.
    pub exact: BTreeSet<String>,
    pub save_account: String,
    pub save_user: String,
    pub ftp_workers: usize,
    /// Thư mục máy tính lúc mới mở. Không lưu: mở lại chương trình là về danh sách ổ đĩa.
    #[serde(skip)]
    pub ftp_local: String,
    /// MB mỗi giây, 0 = không giới hạn.
    pub ftp_limit: usize,
    /// Chia tệp lớn khi tải về thành chừng này đoạn.
    pub ftp_segments: u64,
    /// Các máy đã kết nối được.
    pub hosts: Vec<String>,
    pub log_open: bool,
    /// Phần trăm phóng người dùng tự chỉnh, nhân thêm vào mức theo cửa sổ.
    pub zoom: u8,
    pub ps5: Ps5Tuning,
    pub zstd: ZstdTuning,
    /// Thư mục game PS5 mở gần đây, mới nhất đứng đầu.
    pub recent: Vec<String>,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            host: "192.168.1.2".to_owned(),
            ftp_port: studio_core::net::ftp::DEFAULT_PORT,
            page: String::new(),
            parallel: 1,
            outputs: BTreeMap::new(),
            exact: BTreeSet::new(),
            save_account: String::new(),
            save_user: String::new(),
            ftp_workers: 2,
            ftp_local: String::new(),
            ftp_limit: 0,
            ftp_segments: 1,
            hosts: Vec::new(),
            log_open: true,
            zoom: 100,
            ps5: Ps5Tuning::default(),
            zstd: ZstdTuning::default(),
            recent: Vec::new(),
        }
    }
}

pub fn folder() -> PathBuf {
    env::var_os("LOCALAPPDATA").map_or_else(env::temp_dir, PathBuf::from).join(r"PSVIETHOA\Studio3")
}

fn path() -> PathBuf {
    folder().join("settings.json")
}

impl Settings {
    pub fn remember_source(&mut self, path: &str) {
        self.recent.retain(|p| p != path);
        self.recent.insert(0, path.to_owned());
        self.recent.truncate(6);
    }

    /// Máy vừa kết nối được lên đầu danh sách.
    pub fn remember_host(&mut self) {
        let host = self.host.trim().to_owned();
        self.hosts.retain(|h| *h != host);
        self.hosts.insert(0, host);
        self.hosts.truncate(6);
    }

    /// Tệp thiếu hoặc hỏng thì dùng mặc định: không đáng để chặn người dùng mở chương trình.
    pub fn load() -> Self {
        fs::read(path()).ok().and_then(|raw| serde_json::from_slice(&raw).ok()).unwrap_or_default()
    }

    pub fn save(&self) {
        if let Ok(raw) = serde_json::to_vec_pretty(self)
            && fs::create_dir_all(folder()).is_ok()
        {
            let _ = write_atomic(&path(), &raw);
        }
    }
}
