//! `libSceAmpr.sprx`: hai bản nhúng sẵn và nhận diện bản đang nằm trong game.

use std::{fs, path::Path};

use memchr::memmem;
use sha2::{Digest as _, Sha256};

use super::RUNTIME_PATH;
use crate::{
    Result,
    error::IoContext as _,
    text::{group_digits, hex_upper},
};

pub(super) const NG_NAME: &str = "ampr-emu-ng 0.5.3";
pub(super) const RELEASE_NAME: &str = "ampr_emu 0.4.2.1";
/// Đọc gói zstd + LZ4; cài vào game khi đóng ZSTD. GPL-3.0, nguyên byte từ bản phát hành.
pub(super) const NG: &[u8] = include_bytes!("../../../assets/ampr/ampr-emu-ng-0.5.3.sprx");
/// Bản gốc, trả lại khi giải ZSTD.
pub(super) const RELEASE: &[u8] = include_bytes!("../../../assets/ampr/ampr_emu-0.4.2.1.sprx");

const NG_SHA256: &str = "742F22B7C9993D7AB2462C45AECCB12A8B511ED29D169793CF6B0414E31CD428";
const RELEASE_SHA256: &str = "69E6C4D5E4F5FB83C9E01815DB5861C4C75734ACBF4595CAFA50D4C218116D1A";
/// Các bản ampr-emu-ng cũ hơn, theo bảng pin của ps5-dump-forge.
const OLDER_NG: [(&str, &str); 15] = [
    ("149C46321D93D24CDA4833C9892228BC1C3AE94CC623390A55360CE4D524D1D4", "0.5.2"),
    ("7CA61AFC444F0B44D2F005506DDE16CB43E74DAE4B1E045323B291B8DB1C3D5D", "0.5.1"),
    ("7379E49953D8F14F26B45FF06A863ECEA56AA90A60BA3D5A375F61C52618A174", "0.5.0"),
    ("9C7C41B3216BC4F877D67E3C2E5C9C8F9FFABDD5065F4F3FE0DD98FA7228386F", "0.4.1"),
    ("8320EB65C16565F42031B9D88B15A447039F0FD7E5694FAF5F1CB84CAFDBA218", "0.4.0"),
    ("998F2029B250D954725F864B57F2EEE72AEFBFB88054A3F1C3DF550D4D6C8261", "0.3.5"),
    ("7D1BB260F954B755ED687733E52CCFA38C31440A9B88A6FBBA5B3B75E08BFA26", "0.3.4"),
    ("1C1051F91BC7CBA19B15362B2B832114B53A4C3D6193F50C90FDF1AE5D78D268", "0.3.3"),
    ("9A8F553A68D4E6E6BE11BD9F8D5519B5FAA68560761881966ABFF1DD65BF19F7", "0.3.2"),
    ("BDD93CE2FBCC2D0986B16D77604CC0770D994CCC124B9051BA9F53AEAC39F56F", "0.3.1"),
    ("5F39CA8EBE169AA15D8A8BA8EC2F9CD4195F509D55DAAF4B4EDBFA80B145035C", "0.3.0"),
    ("DC7D59D551071DC7AD2002865EFE9E54EA0393523D1258EC1CE9FC7389A45BC4", "6972875 (sau 0.2.0)"),
    ("7ACB2173D9691B5DFB94EA4007660920B7250111C5FD7A86C6EB91B763AD3D76", "0.2.0"),
    ("69EE3B420C6798FA1B5FB5A9FED75479403BC8A64FE382DB301477B1BF705956", "0.1.0"),
    ("0BF2C3E39580D937C20BC320323F6394FF624FB5839FC1160EF27CEEA764A4F7", "(trước 0.1.0)"),
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RuntimeKind {
    None,
    /// Đọc được gói zstd.
    Ng,
    AmprEmu,
    Other,
}

pub(super) fn classify(game: &Path) -> Result<(RuntimeKind, String)> {
    let path = game.join("fakelib").join("libSceAmpr.sprx");
    if !path.is_file() {
        return Ok((RuntimeKind::None, format!("không có {RUNTIME_PATH}")));
    }
    let data = fs::read(&path).at(&path)?;
    Ok(classify_bytes(&data))
}

fn classify_bytes(data: &[u8]) -> (RuntimeKind, String) {
    let sha = hex_upper(&Sha256::digest(data));
    if sha == NG_SHA256 {
        return (RuntimeKind::Ng, NG_NAME.to_owned());
    }
    if let Some((_, version)) = OLDER_NG.iter().find(|(s, _)| *s == sha) {
        return (RuntimeKind::Ng, format!("ampr-emu-ng {version} (cũ hơn 0.5.3)"));
    }
    if sha == RELEASE_SHA256 {
        return (RuntimeKind::AmprEmu, RELEASE_NAME.to_owned());
    }
    if memmem::find(data, b"AMPRZPK1").is_some() {
        return (RuntimeKind::Ng, format!("{} (bản khác)", embedded_version(data).unwrap_or_else(|| "ampr-emu-ng".to_owned())));
    }
    if memmem::find(data, b"ampr_emu").is_some() {
        return (RuntimeKind::AmprEmu, "ampr_emu (bản khác)".to_owned());
    }
    (RuntimeKind::Other, format!("libSceAmpr.sprx khác ({} byte)", group_digits(data.len() as u64)))
}

/// Tìm chuỗi `ampr-emu-ng X.Y.Z` trong file chạy.
fn embedded_version(data: &[u8]) -> Option<String> {
    const PREFIX: &[u8] = b"ampr-emu-ng ";
    memmem::find_iter(data, PREFIX).find_map(|at| {
        let tail = &data[at + PREFIX.len()..];
        let end = tail.iter().position(|b| !b.is_ascii_digit() && *b != b'.').unwrap_or(tail.len()).min(24);
        let version = std::str::from_utf8(&tail[..end]).ok()?.trim_end_matches('.');
        (version.split('.').count() == 3 && version.split('.').all(|p| !p.is_empty())).then(|| format!("ampr-emu-ng {version}"))
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn embedded_runtimes_match_their_pinned_hashes() {
        assert_eq!(classify_bytes(NG), (RuntimeKind::Ng, NG_NAME.to_owned()));
        assert_eq!(classify_bytes(RELEASE), (RuntimeKind::AmprEmu, RELEASE_NAME.to_owned()));
    }

    #[test]
    fn unknown_builds_are_named_from_their_strings() {
        assert_eq!(classify_bytes(b"..AMPRZPK1..ampr-emu-ng 0.9.12\0").1, "ampr-emu-ng 0.9.12 (bản khác)");
        assert_eq!(classify_bytes(b"xx ampr_emu xx").0, RuntimeKind::AmprEmu);
        assert_eq!(classify_bytes(b"gi do").0, RuntimeKind::Other);
    }
}
