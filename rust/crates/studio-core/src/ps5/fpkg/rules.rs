//! Tệp nào của thư mục game không được đưa vào gói: thứ SDK tự tạo, tàn dư máy dump, tệp rác của hệ điều hành.

use super::casefold::fold;

pub(super) const KEYSTONE: &str = "sce_sys/keystone";
pub(super) const ASSETS_DIR: &str = ".gp5-assets";

const GENERATED_SCE_SYS: [&str; 26] = [
    "keystone",
    "pfs-version.dat",
    "disc_info.dat",
    "ext_info.dat",
    "imagedigs.dat",
    "playgo-chunk.dat",
    "playgo-hash-table.dat",
    "playgo-ficm.dat",
    "playgo-scenario.json",
    "playgo-manifest.xml",
    "playgo-chunk.crc",
    "pfsimage.xml",
    "param.sfo",
    "param_cp_values.json",
    "pronunciation.sig",
    "origin-deltainfo.dat",
    "target-deltainfo.dat",
    "license.info",
    "license.dat",
    "lem_notification.dat",
    "origin-param.json",
    "target-param.json",
    "pfs-region-hints.json",
    "origin-relocinfo.dat",
    "target-relocinfo.dat",
    // Thư mục, nhưng xét chung một chỗ cho gọn.
    "about",
];
const GENERATED_ROOT_DIRS: [&str; 3] = ["sce_suppl", "sce_sc", "playgo-languages"];
const FAKE_LIBRARIES: [&str; 2] = ["fakelib/libsceampr.sprx", "fakelib/libsceplaygo.sprx"];

const JUNK_FILES: [&str; 6] = [".DS_Store", "Thumbs.db", "ehthumbs.db", "ehthumbs_vista.db", "desktop.ini", ".localized"];
const JUNK_DIRS: [&str; 8] = ["__MACOSX", ".Spotlight-V100", ".fseventsd", ".Trashes", ".TemporaryItems", ".AppleDouble", "$RECYCLE.BIN", "System Volume Information"];

pub(crate) fn is_junk_file(name: &str) -> bool {
    (name.starts_with("._") && name.len() > 2) || JUNK_FILES.iter().any(|j| j.eq_ignore_ascii_case(name)) || (name.len() > 4 && has_ext(name, ".url"))
}

pub(crate) fn is_junk_dir(name: &str) -> bool {
    JUNK_DIRS.iter().any(|j| j.eq_ignore_ascii_case(name))
}

/// Đuôi kể cả dấu chấm (".gp5" cũng là đuôi của tệp tên ".gp5"); tên kết thúc bằng dấu chấm thì không có đuôi.
pub(super) fn extension(name: &str) -> &str {
    let base = &name[name.rfind('/').map_or(0, |i| i + 1)..];
    base.rfind('.').map(|dot| &base[dot..]).filter(|ext| ext.len() > 1).unwrap_or_default()
}

pub(super) fn has_ext(name: &str, ext: &str) -> bool {
    extension(name).eq_ignore_ascii_case(ext)
}

/// Lý do không đưa tệp vào gói; `keep_keystone` khi đóng gói game (SDK đã vá để nhận keystone gốc).
pub(super) fn skip_reason(rel: &str, keep_keystone: bool) -> Option<&'static str> {
    if [".gp4", ".gp5", ".esbak"].iter().any(|e| has_ext(rel, e)) {
        return Some("dự án đóng gói cũ");
    }
    let lower = fold(rel);
    if lower.ends_with(".playgo-scenario.json") {
        return Some("kịch bản PlayGo của lần đóng trước");
    }
    // …/saved/config/…/….ini của Unreal: bản dump ghi ra lúc chạy.
    if let Some((_, rest)) = lower.split_once("/saved/config/")
        && rest.contains('/')
        && rest.ends_with(".ini")
    {
        return Some("cấu hình ghi ra lúc chạy");
    }
    match lower.as_str() {
        "ampr_emu.index" => return Some("chỉ mục của bộ giả lập AMPR"),
        "entitlements.txt" | "entitlement_key.dat" => return Some("bản ghi quyền của máy dump"),
        _ => {}
    }
    if FAKE_LIBRARIES.contains(&lower.as_str()) {
        return Some("module giả lập AMPR / PlayGo");
    }
    if is_generated(rel) && !(keep_keystone && rel.eq_ignore_ascii_case(KEYSTONE)) {
        return Some("SDK tự tạo");
    }
    None
}

/// Tệp của bộ giả lập AMPR.
pub(super) fn is_ampr(rel: &str) -> bool {
    matches!(fold(rel).as_str(), "ampr_emu.index" | "fakelib/libsceampr.sprx")
}

/// Tệp SDK tự tạo lại mỗi lần đóng.
pub(crate) fn is_generated(rel: &str) -> bool {
    let mut parts = rel.split('/');
    if !parts.next().is_some_and(|root| fold(root) == "sce_sys") {
        return false;
    }
    let second = parts.next().unwrap_or_default();
    let deeper = parts.next().is_some();
    let generated = GENERATED_SCE_SYS.iter().any(|g| g.eq_ignore_ascii_case(second)) && (!deeper || second.eq_ignore_ascii_case("about"));
    // SDK tự chuyển PNG thành DDS; DDS và auth_info trong bản giải nén là đầu ra, không phải đầu vào.
    generated || has_ext(rel, ".dds") || has_ext(rel, ".auth_info")
}

/// Thư mục ở gốc game bị bỏ nguyên cụm.
pub(super) fn skip_root_dir(name: &str) -> Option<&'static str> {
    let name = fold(name);
    match name.as_str() {
        "decrypted" => Some("bản đã giải mã của máy dump"),
        ASSETS_DIR => Some("tệp tạm của lần đóng trước"),
        n if GENERATED_ROOT_DIRS.contains(&n) => Some("SDK giữ riêng"),
        _ => None,
    }
}

/// Đường dẫn các tệp SDK tự tạo hoặc bị loại: không tính là "thiếu" khi đối chiếu với bảng PlayGo gốc.
pub(super) fn playgo_generated_paths() -> impl Iterator<Item = String> {
    let sce_sys = GENERATED_SCE_SYS.iter().filter(|n| !matches!(**n, "about" | "playgo-scenario.json")).map(|n| format!("sce_sys/{n}"));
    let others = ["sce_sys/about/right.sprx", "ampr_emu.index", "entitlements.txt", "entitlement_key.dat"];
    sce_sys.chain(others.into_iter().chain(FAKE_LIBRARIES).map(str::to_owned))
}

/// Publishing Tools chỉ nhận tên ASCII in được, không `%` `;`, không phần nào kết thúc bằng dấu chấm.
pub(super) fn is_package_path(rel: &str) -> bool {
    rel.bytes().all(|b| matches!(b, b' '..=b'~') && b != b'%' && b != b';') && rel.split('/').all(|p| !p.is_empty() && !p.ends_with('.'))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sdk_outputs_and_dump_leftovers_are_skipped() {
        for bad in [
            "sce_sys/PlayGo-Chunk.dat",
            "sce_sys/about/right.sprx",
            "sce_sys/pic0.DDS",
            "SCE_SYS/trophy2/x.auth_info",
            "ampr_emu.index",
            "fakelib/libSceAmpr.sprx",
            "Game/Saved/Config/PS5/Engine.ini",
            "a/b.gp5",
            "x.playgo-scenario.json",
            "sce_sys/keystone",
        ] {
            assert!(skip_reason(bad, false).is_some(), "{bad}");
        }
        for good in
            ["sce_sys/param.json", "data/pic0.dds", "sce_sys/sub/param.sfo", "Game/Saved/Config/Engine.ini", "fakelib/libSceAppContent.sprx", "sub/ampr_emu.index", "eboot.bin"]
        {
            assert_eq!(skip_reason(good, true), None, "{good}");
        }
        assert_eq!(skip_reason("sce_sys/keystone", true), None);
    }

    #[test]
    fn junk_names() {
        assert!(is_junk_file("._dlc_emu.ini") && is_junk_file("THUMBS.DB") && is_junk_file("a.url") && is_junk_dir("__macosx"));
        assert!(!is_junk_file("._") && !is_junk_file(".url") && !is_junk_file("dlc_emu.ini"));
    }

    #[test]
    fn package_paths() {
        assert!(is_package_path("a b/c-1.bin"));
        for bad in ["a%b", "a;b", "tệp.bin", "a./b", "a//b", "a."] {
            assert!(!is_package_path(bad), "{bad}");
        }
    }
}
