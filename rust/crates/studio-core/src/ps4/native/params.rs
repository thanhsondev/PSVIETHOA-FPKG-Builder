//! param.sfo của gói: các trường chương trình của Sony tự ghi (PUBTOOLINFO, PUBTOOLVER, SYSTEM_VER…) và phiên bản hệ thống tối thiểu mà các tính năng
//! trong gói cần. Các mốc phiên bản đo từ orbis-pub-cmd 3.87.

use std::fmt::Write as _;

use sha2::{Digest as _, Sha256};

use crate::{
    Result,
    package::crypto::Hash,
    ps4::sfo::{Format, Sfo},
};

const LOWEST: u32 = 0x0100_0000;
const TOOL_VERSION: u32 = 0x0387_0000;
/// Từ bản này gói mang ảnh DDS, và bảng discmap đổi cỡ.
pub(super) const DDS_VERSION: u32 = 0x0170_0000;
pub(super) const PLAYGO_SDK_VERSION: u32 = 0x0300_0000;
pub(super) const NEW_KEYS_VERSION: u32 = 0x0500_0000;
pub(super) const PATCH_VERSION: u32 = 0x0170_0000;
pub(super) const PATCHGO_VERSION: u32 = 0x0300_0000;
const DEV_FLAG_VERSION: u32 = 0x0350_0000;
const ATTRIBUTE2_VERSION: u32 = 0x0400_0000;
const ATTRIBUTE2_FLAG_VERSION: u32 = 0x0450_0000;

/// Bit của ATTRIBUTE và ATTRIBUTE2 cần hệ thống mới hơn 1.00 (chỉ cần có trường ATTRIBUTE2 là đã cần 4.00).
const ATTRIBUTE: [(u32, u32); 7] = [(14, 0x0355_0000), (15, 0x0300_0000), (16, 0x0300_0000), (17, 0x0300_0000), (22, 0x0310_0000), (23, 0x0370_0000), (29, 0x0400_0000)];
const ATTRIBUTE2: [(u32, u32); 16] = [
    (6, 0x0500_0000),
    (11, 0x0470_0000),
    (12, 0x0470_0000),
    (13, 0x0500_0000),
    (14, 0x0550_0000),
    (15, 0x0550_0000),
    (16, 0x0550_0000),
    (17, 0x0550_0000),
    (18, 0x0600_0000),
    (20, 0x0650_0000),
    (21, 0x0670_0000),
    (22, 0x0700_0000),
    (23, 0x0505_0000),
    (24, 0x0505_0000),
    (25, 0x0505_0000),
    (26, 0x0505_0000),
];

pub(super) struct Parameters {
    pub sfo: Sfo,
    /// Độ to của nhạc nền (`snd0_loud=…`) công cụ gốc đã đo và ghi trong PUBTOOLINFO của nguồn: giữ lại thay vì giải mã âm thanh để đo lại.
    sound_levels: Vec<String>,
    /// SYSTEM_VER của gói: mức cao nhất trong SDK của các tệp chạy và các tính năng gói dùng.
    pub system: u32,
    /// Phiên bản SDK cao nhất (đã bỏ phần sửa lỗi), 0 khi không tệp nào ghi.
    pub sdk: u32,
}

impl Parameters {
    pub(super) fn parse(raw: &[u8]) -> Result<Self> {
        let sfo = Sfo::parse(raw)?;
        let info = sfo.text("PUBTOOLINFO");
        let sound_levels = info.split(',').filter(|v| v.starts_with("snd0_loud=") || v.starts_with("bgmhome_loud=")).map(str::to_owned).collect();
        Ok(Self { sfo, sound_levels, system: 0, sdk: 0 })
    }

    /// Thêm / sửa các trường tự động của game và bản update. DLC không có SYSTEM_VER.
    ///
    /// `attribute_sdk`: SDK quyết định bit tự động của ATTRIBUTE2: của game, với bản update là của base.
    pub(super) fn apply_application(&mut self, sdk: u32, attribute_sdk: u32, required: u32, app_type: Option<u32>) {
        if let Some(app_type) = app_type {
            self.set_integer("APP_TYPE", app_type);
        }
        self.sdk = sdk & 0xFFFF_F000;
        self.system = self.sdk.max(required).max(LOWEST);
        for i in 1..=7 {
            let key = format!("SERVICE_ID_ADDCONT_ADD_{i}");
            if self.sfo.get(&key).is_none() {
                self.sfo.put(&key, Format::Text, vec![0], 20);
            }
        }
        self.set_integer("SYSTEM_VER", self.system);
        if self.system >= DEV_FLAG_VERSION && self.sfo.get("DEV_FLAG").is_none() {
            self.set_integer("DEV_FLAG", 0);
        }
        if self.system >= ATTRIBUTE2_VERSION {
            // Hai bit này do công cụ đặt theo SDK, giá trị trong nguồn bị bỏ.
            let own = self.sfo.integer("ATTRIBUTE2") & !0x401;
            self.set_integer("ATTRIBUTE2", own | if attribute_sdk >= ATTRIBUTE2_FLAG_VERSION { 0x400 } else { 0 });
        }
        if self.system >= NEW_KEYS_VERSION {
            self.set_integer("PUBTOOLMINVER", 0x0299_0000);
        }
    }

    fn set_integer(&mut self, key: &str, value: u32) {
        self.sfo.put(key, Format::Integer, value.to_le_bytes().to_vec(), 4);
    }

    /// PUBTOOLINFO và PUBTOOLVER. `sizes` (gói, thân, phần đầu PFS) để trống ở lượt đầu: độ dài trường không đổi nên bố trí gói không đổi.
    pub(super) fn set_tool_info(&mut self, created: &str, storage_type: &str, sizes: Option<(u64, u64, u64)>) {
        let mut text = created.to_owned();
        if self.sdk != 0 {
            let _ = write!(text, ",sdk_ver={:08x}", self.sdk);
        }
        if !storage_type.is_empty() {
            let _ = write!(text, ",st_type={storage_type}");
        }
        for value in &self.sound_levels {
            let _ = write!(text, ",{value}");
        }
        if let Some((package, body, cache)) = sizes {
            let _ = write!(text, ",img0_l0_size={},img0_l1_size=0,img0_sc_ksize={},img0_pc_ksize={}", package.div_ceil(1 << 20), body >> 10, cache >> 10);
        }
        text.push('\0');
        self.sfo.put("PUBTOOLINFO", Format::Text, text.into_bytes(), 0x200);
        self.set_integer("PUBTOOLVER", TOOL_VERSION);
    }

    /// `sdk_ver` ghi trong PUBTOOLINFO của một gói có sẵn, 0 nếu không có.
    pub(super) fn recorded_sdk(sfo: &Sfo) -> u32 {
        sfo.text("PUBTOOLINFO").split(',').find_map(|v| v.strip_prefix("sdk_ver=")).and_then(|v| u32::from_str_radix(v, 16).ok()).unwrap_or(0)
    }

    /// Mã băm các trường chính: mọi trường trừ tên, phiên bản, mã và trường tự ghi, theo thứ tự tên.
    pub(super) fn major_digest(&self) -> Hash {
        let mut entries: Vec<_> = self.sfo.entries.iter().collect();
        entries.sort_by(|a, b| a.key.cmp(&b.key));
        let mut hash = Sha256::new();
        for e in entries {
            let own = matches!(e.key.as_str(), "VERSION" | "CONTENT_ID" | "PUBTOOLINFO" | "SYSTEM_VER" | "PARENTAL_LEVEL");
            if own || e.key.starts_with("TITLE") || e.key.starts_with("SERVICE_ID_ADDCONT_ADD_") {
                continue;
            }
            hash.update(&e.key);
            hash.update(if e.format == Format::Integer { format!("0x{:08x}", self.sfo.integer(&e.key)) } else { e.text() });
        }
        hash.finalize().into()
    }

    /// Phiên bản hệ thống tối thiểu theo các tệp metadata và các trường đang có.
    pub(super) fn required_version(&self, entries: impl Iterator<Item = u32>) -> u32 {
        let of_entry = |id: u32| match id {
            0x1201..=0x121F => language(id - 0x1201),
            0x1241..=0x125F => DDS_VERSION.max(language(id - 0x1241)),
            0x1261..=0x127F => language(id - 0x1261),
            0x1004 | 0x1005 => 0x0200_0000, // pronunciation
            0x100B => 0x0350_0000,          // shareparam.json
            0x1600..=0x17FF => 0x0150_0000, // keymap_rp
            _ => LOWEST,
        };
        let of_key = |key: &str| match key {
            "ATTRIBUTE2" => ATTRIBUTE2_VERSION,
            "REMOTE_PLAY_KEY_ASSIGN" => 0x0150_0000,
            _ if key.starts_with("USER_DEFINED_PARAM_") => 0x0150_0000,
            _ => key.strip_prefix("TITLE_").and_then(|n| n.parse().ok()).map_or(LOWEST, language),
        };
        let of_bits = |key: &str, table: &[(u32, u32)]| {
            let value = self.sfo.integer(key);
            table.iter().filter(|(bit, _)| value >> bit & 1 != 0).map(|(_, version)| *version).max().unwrap_or(LOWEST)
        };
        let keys = self.sfo.entries.iter().map(|e| of_key(&e.key));
        entries.map(of_entry).chain(keys).chain([of_bits("ATTRIBUTE", &ATTRIBUTE), of_bits("ATTRIBUTE2", &ATTRIBUTE2)]).max().unwrap_or(LOWEST)
    }
}

/// Ngôn ngữ thêm sau: 21–22 từ 2.50, 23–29 từ 5.00.
fn language(index: u32) -> u32 {
    match index {
        21 | 22 => 0x0250_0000,
        23..=29 => 0x0500_0000,
        _ => LOWEST,
    }
}
