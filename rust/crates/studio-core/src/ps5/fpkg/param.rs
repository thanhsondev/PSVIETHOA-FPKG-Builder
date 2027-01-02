//! param.json trong gói: DRM chuẩn, phiên bản SDK, firmware tối thiểu và mức cỡ gói mà SDK yêu cầu khai báo.

use std::path::Path;

use super::json::Json;
use crate::{Error, Result};

const MIB: u64 = 1 << 20;
/// Giới hạn từng mức cỡ gói của SDK 2.79, byte chưa nén.
const STANDARD_LIMIT: u64 = 162_514_599_936;
const LV1_LIMIT: u64 = 195_878_191_104;
pub(super) const LV2_LIMIT: u64 = 260_436_918_272;
const ADDCONT_MOUNT_LV2_LIMIT: u64 = 97_945_387_008;
const LV2_FILE_LIMIT: usize = 500_000;
const VERSION_MASK: u64 = 0xFFFF_0000_0000_0000;

pub(super) const SDK_VERSION: &str = "sdkVersion";
pub(super) const REQUIRED_FW: &str = "requiredSystemSoftwareVersion";
pub(super) const DRM: &str = "applicationDrmType";

/// Những gì người dùng cho phép sửa thêm trên param.json của gói (nguồn luôn giữ nguyên).
#[derive(Debug, Clone, Default)]
pub struct ParamEdit {
    /// Không hạ firmware tối thiểu xuống bằng phiên bản SDK.
    pub keep_required_fw: bool,
    /// Đổi Content ID của gói, kéo theo Title ID.
    pub content_id: Option<String>,
    /// Giữ địa chỉ kiểm tra bản cập nhật của Sony.
    pub keep_version_uri: bool,
    /// Đặt attribute3 về 0: mất cờ PS5 Pro, 120 Hz, VRR.
    pub clear_attribute3: bool,
    pub content_version: Option<String>,
    pub title: Option<String>,
    /// Ghi phiên bản SDK này thay cho phiên bản suy từ eboot.bin.
    pub sdk_version: Option<u64>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct SizeClass {
    pub attribute_pub: u8,
    pub mount_level: u8,
    pub estimated: u64,
}

/// Mức nhỏ nhất chứa được `unpacked` byte cộng phần dự phòng; mức mount DLC chỉ hạ khi bắt buộc.
pub(super) fn choose_size(unpacked: u64, files: usize, mount: u8) -> Result<SizeClass> {
    let estimated = unpacked + (512 * MIB).max(unpacked.div_ceil(100)) + files as u64 * 4096;
    let mut mount_level = mount;
    if mount_level == 2 && estimated > ADDCONT_MOUNT_LV2_LIMIT {
        mount_level = 1;
    }
    if mount_level == 1 && estimated > LV1_LIMIT {
        mount_level = 0;
    }
    let attribute_pub = if mount_level == 2 || estimated <= STANDARD_LIMIT {
        0
    } else if estimated <= LV1_LIMIT {
        1
    } else if files > LV2_FILE_LIMIT {
        return Err(Error::invalid(format!("Gói lớn mức 2 chỉ nhận tối đa {LV2_FILE_LIMIT} tệp, game này có {files}.")));
    } else {
        2
    };
    Ok(SizeClass { attribute_pub, mount_level, estimated })
}

pub(super) fn mount_level(param: &Json) -> Result<u8> {
    let Some(kernel) = param.get("kernel") else { return Ok(0) };
    if !kernel.is_obj() {
        return Err(Error::invalid("param.json: khoá kernel phải là một nhóm."));
    }
    let Some(level) = kernel.get("addcontMountLevel") else { return Ok(0) };
    level.as_int().and_then(|n| u8::try_from(n).ok()).filter(|n| *n <= 2).ok_or_else(|| Error::invalid("param.json: kernel.addcontMountLevel phải là 0, 1 hoặc 2."))
}

pub(super) fn parse(bytes: &[u8], path: &Path) -> Result<Json> {
    match Json::parse(bytes) {
        Ok(v) if v.is_obj() => Ok(v),
        Ok(_) => Err(Error::invalid(format!("{}: phải là một nhóm khoá.", path.display()))),
        Err(why) => Err(Error::invalid(format!("{}: {why}", path.display()))),
    }
}

/// `EP0001-PPSA00001_00-XXXXXXXXXXXXXXXX`.
#[must_use]
pub fn is_content_id(id: &str) -> bool {
    let b = id.as_bytes();
    b.len() == 36
        && b.iter().enumerate().all(|(i, c)| match i {
            0 | 1 | 7..=10 => c.is_ascii_uppercase(),
            2..=5 | 11..=15 | 17 | 18 => c.is_ascii_digit(),
            6 | 19 => *c == b'-',
            16 => *c == b'_',
            _ => c.is_ascii_uppercase() || c.is_ascii_digit(),
        })
}

/// `contentId` của gói. Đĩa bán ở nhiều vùng có khi mang mã của vùng khác trong `contentId`; SDK bắt nó khớp `titleId`,
/// là mã máy dùng cho thư mục cài và save.
pub(super) fn content_id(param: &Json) -> Result<String> {
    let id = param.str_at("contentId").filter(|s| !s.is_empty()).ok_or_else(|| Error::invalid("param.json không có contentId."))?;
    if !is_content_id(id) {
        return Err(Error::invalid(format!("contentId trong param.json sai dạng: {id}")));
    }
    let title = param.str_at("titleId").filter(|t| t.len() == 9 && t.is_ascii()).unwrap_or(&id[7..16]);
    Ok(Some(format!("{}{title}{}", &id[..7], &id[16..])).filter(|fixed| is_content_id(fixed)).unwrap_or_else(|| id.to_owned()))
}

pub(super) fn default_language(param: &Json) -> &str {
    param.get("localizedParameters").and_then(|l| l.str_at("defaultLanguage")).filter(|s| !s.is_empty()).unwrap_or("en-US")
}

/// Phiên bản nội dung `NN.NNN.NNN`; cũng nhận dạng ngắn `N.N`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub struct ContentVersion {
    pub major: u16,
    pub minor: u16,
    pub patch: u16,
}

impl ContentVersion {
    #[must_use]
    pub fn parse(text: &str) -> Option<Self> {
        let mut parts = text.trim().split('.');
        let mut part = |max: u16| {
            let p = parts.next()?;
            if p.is_empty() || !p.bytes().all(|b| b.is_ascii_digit()) { None } else { p.parse().ok().filter(|n| *n <= max) }
        };
        let (major, minor) = (part(99)?, part(999)?);
        let patch = if text.trim().matches('.').count() == 1 { 0 } else { part(999)? };
        parts.next().is_none().then_some(Self { major, minor, patch })
    }

    /// Phần trong tên gói: `A0100-V0100`.
    #[must_use]
    pub fn name_part(self) -> String {
        format!("{:02}{:02}", self.major, self.minor)
    }
}

impl std::fmt::Display for ContentVersion {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{:02}.{:03}.{:03}", self.major, self.minor, self.patch)
    }
}

fn hex_version(text: &str) -> Option<u64> {
    let digits = text.strip_prefix("0x")?;
    if digits.len() == 16 && digits.bytes().all(|b| b.is_ascii_hexdigit()) { u64::from_str_radix(digits, 16).ok() } else { None }
}

/// Phiên bản SDK dạng `9.00` thành mã 64 bit trong param.json.
#[must_use]
pub fn parse_sdk(text: &str) -> Option<u64> {
    let (major, minor) = text.trim().split_once('.').unwrap_or((text.trim(), "00"));
    let digits = |s: &str| (1..=2).contains(&s.len()) && s.bytes().all(|b| b.is_ascii_digit());
    if !digits(major) || minor.len() != 2 || !digits(minor) {
        return None;
    }
    let part = |s: &str| u64::from_str_radix(s, 16).ok();
    Some(part(major)? << 56 | part(minor)? << 48).filter(|v| *v >> 56 != 0)
}

/// Khoá ghi phiên bản trong `param`, dạng `9.00`; `None` nếu thiếu hoặc bằng 0.
pub(super) fn version_at(param: &Json, key: &str) -> Option<String> {
    param.str_at(key).and_then(hex_version).filter(|v| *v != 0).map(firmware)
}

fn firmware(v: u64) -> String {
    format!("{:X}.{:02X}", v >> 56, (v >> 48) & 0xFF)
}

/// Sửa `param` thành bản đưa vào gói game; trả về các dòng mô tả thay đổi.
pub(super) fn normalize_app(param: &mut Json, edit: &ParamEdit, size: Option<SizeClass>, inferred_sdk: Option<u64>) -> Result<Vec<String>> {
    let mut changes = apply_sdk(param, inferred_sdk, edit.sdk_version)?;
    if param.str_at(DRM) != Some("standard") {
        let old = param.str_at(DRM).unwrap_or("không có").to_owned();
        param.set(DRM, "standard".into());
        changes.push(format!("{DRM}: {old} → standard"));
    }
    apply_edit(param, edit, &mut changes);
    if let Some(size) = size {
        apply_size(param, size)?;
    }
    Ok(changes)
}

/// Gói DLC: SDK từ chối hai khoá chỉ dành cho game.
pub(super) fn normalize_dlc(param: &mut Json, edit: &ParamEdit) -> Vec<String> {
    let mut changes: Vec<_> = ["applicationCategoryType", DRM].into_iter().filter(|k| param.remove(k)).map(|k| format!("bỏ {k}")).collect();
    apply_edit(param, edit, &mut changes);
    changes
}

fn apply_sdk(param: &mut Json, inferred: Option<u64>, wanted: Option<u64>) -> Result<Vec<String>> {
    let mut changes = Vec::new();
    let Some(sdk) = wanted.or(inferred).filter(|v| *v != 0) else { return Ok(changes) };
    let read = |param: &Json, key: &str| match param.get(key) {
        None => Ok(0),
        Some(v) => v.as_str().and_then(hex_version).ok_or_else(|| Error::invalid(format!("param.json: {key} phải có dạng 0x và 16 chữ số hex."))),
    };
    let mut current = if wanted.is_some() { 0 } else { read(param, SDK_VERSION)? };
    if current == 0 {
        current = sdk;
        param.set(SDK_VERSION, Json::Str(format!("0x{sdk:016X}")));
        changes.push(format!("{SDK_VERSION} → {} ({})", firmware(sdk), if wanted.is_some() { "người dùng chọn" } else { "lấy từ eboot.bin" }));
    }
    let required = read(param, REQUIRED_FW)?;
    if required < current {
        param.set(REQUIRED_FW, Json::Str(format!("0x{current:016X}")));
        changes.push(format!("firmware tối thiểu: {} → {}", firmware(required), firmware(current)));
    }
    Ok(changes)
}

fn apply_edit(param: &mut Json, edit: &ParamEdit, changes: &mut Vec<String>) {
    // Địa chỉ update của Sony: máy sẽ đòi tải bản mới.
    if !edit.keep_version_uri && param.str_at("versionFileUri").is_some_and(|s| !s.is_empty()) {
        param.set("versionFileUri", "".into());
        changes.push("xoá versionFileUri".to_owned());
    }
    if edit.clear_attribute3 && param.get("attribute3").and_then(Json::as_int).is_some_and(|n| n != 0) {
        param.set("attribute3", 0_i64.into());
        changes.push("attribute3 → 0".to_owned());
    }
    let version = |param: &Json, key: &str| param.str_at(key).and_then(hex_version);
    if !edit.keep_required_fw
        && let (Some(sdk), Some(required)) = (version(param, SDK_VERSION), version(param, REQUIRED_FW))
        && sdk & VERSION_MASK != 0
        && required > sdk & VERSION_MASK
    {
        let target = sdk & VERSION_MASK;
        param.set(REQUIRED_FW, Json::Str(format!("0x{target:016x}")));
        changes.push(format!("firmware tối thiểu: {} → {}", firmware(required), firmware(target)));
    }
    if let Some(wanted) = edit.content_version.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        let old = param.str_at("contentVersion").unwrap_or_default().to_owned();
        let same = old == wanted || ContentVersion::parse(&old).is_some_and(|v| Some(v) == ContentVersion::parse(wanted));
        if !same {
            param.set("contentVersion", wanted.into());
            changes.push(format!("contentVersion: {old} → {wanted}"));
        }
    }
    if let Some(wanted) = edit.title.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        let language = default_language(param).to_owned();
        if let Some(block) = param.get_mut("localizedParameters").and_then(|l| l.get_mut(&language)).filter(|b| b.is_obj() && b.str_at("titleName") != Some(wanted)) {
            block.set("titleName", wanted.into());
            changes.push(format!("tên game ({language}) → {wanted}"));
        }
    }
}

fn apply_size(param: &mut Json, size: SizeClass) -> Result<()> {
    let is_game = match param.get("applicationCategoryType") {
        Some(Json::Num(n)) => n.parse::<f64>().is_ok_and(|n| n == 0.0),
        Some(Json::Bool(b)) => !b,
        _ => false,
    };
    if !is_game {
        return Err(Error::invalid("param.json: applicationCategoryType phải là 0. SDK chỉ tự chọn cỡ gói cho game PS5."));
    }
    param.set("attributePub", i64::from(size.attribute_pub).into());
    if size.mount_level != mount_level(param)? {
        if param.get("kernel").is_none() {
            param.set("kernel", Json::Obj(Vec::new()));
        }
        if let Some(kernel) = param.get_mut("kernel") {
            kernel.set("addcontMountLevel", i64::from(size.mount_level).into());
        }
    }
    if let Some(kernel) = param.get_mut("kernel") {
        kernel.remove("appSizeInGib");
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sdk_versions_are_read_from_plain_numbers() {
        assert_eq!(parse_sdk("9.00"), Some(0x0900_0000_0000_0000));
        assert_eq!(parse_sdk(" 10.40 "), Some(0x1040_0000_0000_0000));
        assert_eq!(parse_sdk("4"), Some(0x0400_0000_0000_0000));
        assert!(["", "0", "9.5", "9.x0", "123.00", "+1.00"].iter().all(|t| parse_sdk(t).is_none()));
    }

    const GB: u64 = 1_000_000_000;

    #[test]
    fn size_classes_follow_sdk_279() {
        let pick = |gb: u64, mount| choose_size(gb * GB, 100, mount).map(|s| (s.attribute_pub, s.mount_level)).expect("chọn được");
        assert_eq!(pick(50, 0), (0, 0));
        assert_eq!(pick(50, 2), (0, 2));
        assert_eq!(pick(120, 2), (0, 1));
        assert_eq!(pick(170, 2), (1, 1));
        assert_eq!(pick(200, 1), (2, 0));
        assert_eq!(pick(400, 0), (2, 0));
        assert!(choose_size(200 * GB, 500_001, 0).is_err());
        assert_eq!(choose_size(1, 2, 0).expect("nhỏ").estimated, 1 + (512 << 20) + 8192);
    }

    fn normalized(src: &str, edit: &ParamEdit, sdk: Option<u64>) -> (Json, usize) {
        let mut v = Json::parse(src.as_bytes()).expect("đọc");
        let n = normalize_app(&mut v, edit, None, sdk).expect("chuẩn hoá").len();
        (v, n)
    }

    #[test]
    fn sdk_version_comes_from_eboot_only_when_missing() {
        let (v, _) = normalized(r#"{"sdkVersion":"0x0000000000000000","requiredSystemSoftwareVersion":"0x0400000000000000"}"#, &ParamEdit::default(), Some(0x0900_0000_0000_0000));
        assert_eq!(
            v.to_python(),
            "{\n  \"sdkVersion\": \"0x0900000000000000\",\n  \"requiredSystemSoftwareVersion\": \"0x0900000000000000\",\n  \"applicationDrmType\": \"standard\"\n}"
        );
        let src = r#"{"applicationDrmType":"standard","sdkVersion":"0x0800000000000000","requiredSystemSoftwareVersion":"0x0800000000000000"}"#;
        assert_eq!(normalized(src, &ParamEdit::default(), Some(0x0900_0000_0000_0000)).1, 0);
    }

    #[test]
    fn firmware_is_lowered_to_the_sdk() {
        let src = r#"{"applicationDrmType":"standard","sdkVersion":"0x0702000100000000","requiredSystemSoftwareVersion":"0x1240000000000000"}"#;
        let (v, n) = normalized(src, &ParamEdit::default(), None);
        assert_eq!((v.str_at(REQUIRED_FW), n), (Some("0x0702000000000000"), 1));
        assert_eq!(normalized(src, &ParamEdit { keep_required_fw: true, ..ParamEdit::default() }, None).1, 0);
    }

    #[test]
    fn title_and_version_are_changed_on_request() {
        let src = r#"{"applicationDrmType":"standard","contentVersion":"01.000.000","localizedParameters":{"defaultLanguage":"en-US","en-US":{"titleName":"A"}}}"#;
        let same = ParamEdit { content_version: Some("1.0".into()), title: Some("A".into()), ..ParamEdit::default() };
        assert_eq!(normalized(src, &same, None).1, 0);
        let new = ParamEdit { content_version: Some("01.050.000".into()), title: Some("A Việt Hóa".into()), ..ParamEdit::default() };
        let (v, n) = normalized(src, &new, None);
        assert_eq!((v.str_at("contentVersion"), n), (Some("01.050.000"), 2));
    }

    #[test]
    fn dlc_loses_the_game_only_keys() {
        let mut v = Json::parse(br#"{"applicationCategoryType":0,"applicationDrmType":"free","contentId":"x"}"#).expect("đọc");
        normalize_dlc(&mut v, &ParamEdit::default());
        assert_eq!(v, Json::obj([("contentId", "x".into())]));
    }

    #[test]
    fn versions_and_ids() {
        assert_eq!(ContentVersion::parse("1.5").map(|v| v.to_string()).as_deref(), Some("01.005.000"));
        assert_eq!(ContentVersion::parse("01.050.003").map(ContentVersion::name_part).as_deref(), Some("0150"));
        for bad in ["", "1", "1.", "100.0", "1.0.0.0", "+1.0", "a.b"] {
            assert_eq!(ContentVersion::parse(bad), None, "{bad}");
        }
        assert!(is_content_id("EP0001-PPSA99999_00-TESTDLC000000001"));
        let id =
            |title: &str| content_id(&Json::parse(format!(r#"{{"contentId":"UP0177-PPSA10872_00-APPLICATION00000","titleId":"{title}"}}"#).as_bytes()).expect("json")).expect("mã");
        assert_eq!(id("PPSA10873"), "UP0177-PPSA10873_00-APPLICATION00000");
        assert_eq!(id("ppsa1"), "UP0177-PPSA10872_00-APPLICATION00000");
        assert!(!is_content_id("EP0001-PPSA99999_00-testdlc000000001") && !is_content_id("EP0001"));
    }
}
