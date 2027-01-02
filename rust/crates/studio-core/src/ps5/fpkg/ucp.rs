//! Tệp UCP (cúp và hoạt động): Publishing Tools dừng cả lượt nếu một UCP sai mã băm hoặc hỏng. Mã băm sai thì tính
//! lại; UCP hoạt động thiếu hoặc hỏng thì thay bằng UCP rỗng đúng mã NPWR ghi trong npbind.dat.

use std::{
    collections::HashMap,
    fs,
    path::{Path, PathBuf},
};

use sha1::{Digest as _, Sha1};

use super::{casefold::fold, json::Json};
use crate::{
    Result,
    bytes::{be32_at, be64_at},
    error::IoContext as _,
    fsutil::create_parent,
};

const MAGIC: u32 = 0xB228_C60A;
const NPBIND_MAGIC: u32 = 0xD294_A018;
const NPBIND_SIZE: usize = 0x214;
const HEADER: usize = 0x60;
const ENTRY: usize = 0x40;
const DIGEST: std::ops::Range<usize> = 0x1C..0x30;
pub(super) const MAX_SIZE: u64 = 128 << 20;

const MEMBERS: [&str; 4] = ["enum_definition.json", "events_definition.json", "stats_definition.json", "stats_extraction.json"];

fn be16(b: &[u8], at: usize) -> usize {
    usize::from(u16::from_be_bytes([b[at], b[at + 1]]))
}

fn digest(data: &[u8]) -> [u8; 20] {
    let mut h = Sha1::new();
    h.update(&data[..DIGEST.start]);
    h.update([0; 20]);
    h.update(&data[DIGEST.end..]);
    h.finalize().into()
}

fn with_digest(mut data: Vec<u8>) -> Vec<u8> {
    let d = digest(&data);
    data[DIGEST].copy_from_slice(&d);
    data
}

/// `sce_sys/trophy2/*.ucp`, `sce_sys/uds/*.ucp`.
pub(super) fn is_candidate(rel: &str) -> bool {
    let parts: Vec<_> = rel.split('/').collect();
    matches!(parts[..], [root, dir, name] if root.eq_ignore_ascii_case("sce_sys")
        && (dir.eq_ignore_ascii_case("trophy2") || dir.eq_ignore_ascii_case("uds"))
        && super::rules::has_ext(name, ".ucp"))
}

/// Bảng mục của UCP; `Err` nói chỗ hỏng.
fn unpack(data: &[u8]) -> Result<Vec<(String, &[u8])>, String> {
    if data.len() < HEADER || be32_at(data, 0) != MAGIC {
        return Err("không phải tệp UCP".into());
    }
    if be32_at(data, 4) != 1 {
        return Err(format!("phiên bản UCP lạ {}", be32_at(data, 4)));
    }
    if be64_at(data, 8) != data.len() as u64 {
        return Err(format!("dài {} byte nhưng header ghi {}", data.len(), be64_at(data, 8)));
    }
    if be32_at(data, 0x14) as usize != ENTRY {
        return Err(format!("cỡ mục lạ {}", be32_at(data, 0x14)));
    }
    let count = be32_at(data, 0x10) as usize;
    let table_end = HEADER + count * ENTRY;
    if table_end > data.len() {
        return Err(format!("{count} mục không nằm vừa trong tệp"));
    }
    let slice = |at: u64, len: u64| {
        let (at, len) = (usize::try_from(at).ok()?, usize::try_from(len).ok()?);
        if at < table_end { None } else { data.get(at..at.checked_add(len)?) }
    };
    data[HEADER..table_end]
        .as_chunks::<ENTRY>()
        .0
        .iter()
        .enumerate()
        .map(|(i, e)| {
            let name = e[..0x20].split(|&b| b == 0).next().unwrap_or_default();
            let body = slice(be64_at(e, 0x20), be64_at(e, 0x28)).ok_or_else(|| format!("mục {i} trỏ ra ngoài tệp"))?;
            Ok((name.iter().copied().map(char::from).collect(), body))
        })
        .collect()
}

pub(super) enum State {
    Good,
    /// Chỉ sai mã băm: nội dung đã sửa.
    Fixed(Vec<u8>),
    Broken(String),
}

pub(super) fn inspect(data: Vec<u8>) -> State {
    match unpack(&data) {
        Err(why) => State::Broken(why),
        Ok(_) if data[DIGEST] == digest(&data) => State::Good,
        Ok(_) => State::Fixed(with_digest(data)),
    }
}

fn is_npwr(s: &str) -> bool {
    s.len() == 12
        && s.bytes().enumerate().all(|(i, b)| {
            if i < 4 {
                b == b"NPWR"[i]
            } else if i == 9 {
                b == b'_'
            } else {
                b.is_ascii_digit()
            }
        })
}

fn npbind_ids(data: &[u8]) -> Result<Vec<String>, String> {
    if data.len() != NPBIND_SIZE || be32_at(data, 0) != NPBIND_MAGIC {
        return Err("không phải npbind.dat".into());
    }
    if be32_at(data, 4) != 1 || be32_at(data, 0x0C) as usize != data.len() || Sha1::digest(&data[..0x200])[..] != data[0x200..] {
        return Err("npbind.dat sai phiên bản, cỡ hoặc mã SHA-1".into());
    }
    let (entry, count) = (be32_at(data, 0x14) as usize, be32_at(data, 0x1C) as usize);
    if entry < 4 || count.checked_mul(entry).is_none_or(|n| 0x80 + n > 0x200) {
        return Err(format!("npbind.dat ghi {count} mục × {entry} byte, không vừa"));
    }
    (0..count)
        .map(|i| {
            let mut rest = &data[0x80 + i * entry..0x80 + (i + 1) * entry];
            while rest.len() >= 4 && be16(rest, 0) != 0 {
                let (tag, len) = (be16(rest, 0), be16(rest, 2));
                let value = rest.get(4..4 + len).ok_or_else(|| format!("npbind.dat: mục {i} bị cụt"))?;
                if tag == 0x10 {
                    let raw = value.split(|&b| b == 0).next().unwrap_or_default();
                    let id = std::str::from_utf8(raw).ok().filter(|s| is_npwr(s));
                    return id.map(str::to_owned).ok_or_else(|| format!("npbind.dat: mục {i} có mã NPWR sai"));
                }
                rest = &rest[4 + len..];
            }
            Err(format!("npbind.dat: mục {i} không có mã NPWR"))
        })
        .collect()
}

enum Problem {
    /// Nội dung đúng, chỉ mã băm cũ.
    StaleDigest,
    Bad(String),
}

/// Kiểm UCP hoạt động: đủ bốn tệp JSON và đúng mã NPWR của game.
fn check_uds(data: &[u8], npwr: &str) -> Option<Problem> {
    let members = match unpack(data) {
        Ok(m) => m,
        Err(why) => return Some(Problem::Bad(why)),
    };
    let mut problems = Vec::new();
    for (i, (name, _)) in members.iter().enumerate() {
        if name.is_empty() || name.contains(['/', '\\']) || name == "." || name == ".." || members[..i].iter().any(|(n, _)| n == name) {
            return Some(Problem::Bad(format!("mục {i} có tên rỗng, trùng hoặc không an toàn")));
        }
    }
    let missing: Vec<_> = MEMBERS.into_iter().filter(|m| !members.iter().any(|(n, _)| n == m)).collect();
    if !missing.is_empty() {
        problems.push(format!("thiếu {}", missing.join(", ")));
    }
    for (name, body) in members.iter().filter(|(n, _)| n != "events_definition.json" && MEMBERS.contains(&n.as_str())) {
        match Json::parse(body) {
            Err(why) => problems.push(format!("{name}: {why}")),
            Ok(v) if v.str_at("npCommunicationId") != Some(npwr) => problems.push(format!("{name} không ghi mã {npwr}")),
            Ok(_) => {}
        }
    }
    if !problems.is_empty() {
        return Some(Problem::Bad(problems.join("; ")));
    }
    let want = digest(data);
    (data[DIGEST] != want).then_some(Problem::StaleDigest)
}

fn pack(members: &[(&str, String)]) -> Vec<u8> {
    let mut out = vec![0u8; HEADER + ENTRY * members.len()];
    out[..4].copy_from_slice(&MAGIC.to_be_bytes());
    out[7] = 1;
    out[0x13] = u8::try_from(members.len()).unwrap_or_default();
    out[0x17] = 0x40;
    for (i, (name, body)) in members.iter().enumerate() {
        let (at, e) = (out.len() as u64, HEADER + i * ENTRY);
        out[e..e + name.len()].copy_from_slice(name.as_bytes());
        out[e + 0x20..e + 0x28].copy_from_slice(&at.to_be_bytes());
        out[e + 0x28..e + 0x30].copy_from_slice(&(body.len() as u64).to_be_bytes());
        out.extend(body.as_bytes());
        // Luôn thêm 1..16 byte đệm, kể cả khi đã chẵn.
        out.resize((out.len() / 16 + 1) * 16, 0);
    }
    let size = out.len() as u64;
    out[8..0x10].copy_from_slice(&size.to_be_bytes());
    with_digest(out)
}

fn stub(npwr: &str) -> Vec<u8> {
    let with_id = |prefix: &str, list: &str| format!(r#"{{"schemaVersion": "1.1", "npCommunicationId": "{npwr}", "{prefix}Revision": 1, "{list}": []}}"#);
    pack(&[
        (MEMBERS[0], with_id("enumDefinition", "enumArray")),
        (MEMBERS[1], r#"{"configurationId": 54474, "events": [], "nextOffset": 0, "previousOffset": 0, "totalItemCount": 0}"#.to_owned()),
        (MEMBERS[2], with_id("statsDefinition", "statDefinitionArray")),
        (MEMBERS[3], with_id("statsExtraction", "statsExtractionRuleArray")),
    ])
}

/// UCP hoạt động đã chuẩn bị: `index` là tệp nguồn bị thay, `None` là tệp nguồn không có.
#[derive(Debug, PartialEq, Eq)]
pub(super) struct UdsFix {
    pub index: Option<usize>,
    pub rel: String,
    pub path: PathBuf,
}

/// Đối chiếu `sce_sys/uds/udsNN.ucp` với npbind.dat, ghi bản sửa hoặc bản rỗng vào `generated/uds`.
pub(super) fn prepare_uds(files: &[(&str, &Path)], generated: &Path, log: &mut Vec<String>) -> Result<Vec<UdsFix>> {
    let by_name: HashMap<String, usize> = files.iter().enumerate().map(|(i, (rel, _))| (fold(rel), i)).collect();
    let Some(&npbind) = by_name.get("sce_sys/uds/npbind.dat") else { return Ok(Vec::new()) };
    let ids = match npbind_ids(&fs::read(files[npbind].1).at(files[npbind].1)?) {
        Ok(ids) => ids,
        Err(why) => {
            log.push(format!("! {why}; giữ nguyên các tệp UCP hoạt động."));
            return Ok(Vec::new());
        }
    };
    let mut fixes = Vec::new();
    for (i, npwr) in ids.iter().enumerate() {
        let rel = format!("sce_sys/uds/uds{i:02}.ucp");
        let index = by_name.get(&rel).copied();
        let data = index.map(|i| fs::read(files[i].1).at(files[i].1)).transpose()?;
        let (body, why) = match data {
            None => (stub(npwr), "thiếu trong nguồn".to_owned()),
            Some(data) => match check_uds(&data, npwr) {
                None => continue,
                Some(Problem::StaleDigest) => {
                    log.push(format!("Sửa mã băm của {rel}, giữ nguyên nội dung."));
                    (with_digest(data), String::new())
                }
                Some(Problem::Bad(why)) => (stub(npwr), why),
            },
        };
        if !why.is_empty() {
            log.push(format!("! {rel} {why}: dùng UCP rỗng cho {npwr}, tệp nguồn giữ nguyên."));
        }
        let path = generated.join("uds").join(format!("uds{i:02}.ucp"));
        create_parent(&path)?;
        fs::write(&path, body).at(&path)?;
        fixes.push(UdsFix { index, rel: index.map_or(rel, |i| files[i].0.to_owned()), path });
    }
    Ok(fixes)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn npbind(ids: &[&str]) -> Vec<u8> {
        let mut d = vec![0u8; NPBIND_SIZE];
        d[..4].copy_from_slice(&NPBIND_MAGIC.to_be_bytes());
        d[7] = 1;
        d[0x0E..0x10].copy_from_slice(&[2, 0x14]);
        d[0x16..0x18].copy_from_slice(&[0, 0x40]);
        d[0x1F] = u8::try_from(ids.len()).expect("ít");
        for (i, id) in ids.iter().enumerate() {
            let at = 0x80 + i * 0x40;
            d[at + 1] = 0x10;
            d[at + 3] = 12;
            d[at + 4..at + 16].copy_from_slice(id.as_bytes());
        }
        let h = Sha1::digest(&d[..0x200]);
        d[0x200..].copy_from_slice(&h);
        d
    }

    #[test]
    fn stub_is_a_valid_ucp_for_its_id() {
        let s = stub("NPWR12345_00");
        assert!(check_uds(&s, "NPWR12345_00").is_none());
        assert!(matches!(check_uds(&s, "NPWR99999_00"), Some(Problem::Bad(_))));
        assert!(s.len().is_multiple_of(16));
    }

    #[test]
    fn stale_digest_is_repaired_without_touching_members() {
        let good = stub("NPWR12345_00");
        let mut stale = good.clone();
        stale[0x1C] ^= 0xFF;
        match inspect(stale) {
            State::Fixed(fixed) => assert_eq!(fixed, good),
            State::Good | State::Broken(_) => panic!("phải sửa được"),
        }
        assert!(matches!(inspect(good[..good.len() - 1].to_vec()), State::Broken(_)));
        let mut far = good;
        far[HEADER + 0x20..HEADER + 0x28].fill(0xFF);
        assert!(matches!(inspect(far), State::Broken(_)));
    }

    #[test]
    fn missing_and_broken_activity_files_get_a_stub() {
        let t = tempfile::tempdir().expect("tạm");
        let put = |name: &str, data: &[u8]| {
            let p = t.path().join(name);
            fs::write(&p, data).expect("ghi");
            p
        };
        let ids = ["NPWR00001_00", "NPWR00002_00", "NPWR00003_00", "NPWR00004_00"];
        let bind = put("npbind.dat", &npbind(&ids));
        let good = put("a", &stub(ids[0]));
        let broken = put("b", b"hong");
        let mut stale = stub(ids[3]);
        stale[0x20] ^= 1;
        let stale = put("d", &stale);
        let files: Vec<(&str, &Path)> =
            vec![("sce_sys/uds/npbind.dat", &bind), ("sce_sys/uds/uds00.ucp", &good), ("sce_sys/uds/UDS01.ucp", &broken), ("sce_sys/uds/uds03.ucp", &stale)];
        let mut log = Vec::new();
        let fixes = prepare_uds(&files, &t.path().join("gen"), &mut log).expect("chuẩn bị");
        assert_eq!(
            fixes.iter().map(|f| (f.index, f.rel.as_str())).collect::<Vec<_>>(),
            [(Some(2), "sce_sys/uds/UDS01.ucp"), (None, "sce_sys/uds/uds02.ucp"), (Some(3), "sce_sys/uds/uds03.ucp")]
        );
        for (fix, id) in fixes.iter().zip(&ids[1..]) {
            assert_eq!(fs::read(&fix.path).expect("đọc"), stub(id));
        }
    }

    #[test]
    fn bad_npbind_leaves_files_alone() {
        let t = tempfile::tempdir().expect("tạm");
        let p = t.path().join("n");
        let mut d = npbind(&["NPWR00001_00"]);
        d[0x90] ^= 1;
        fs::write(&p, d).expect("ghi");
        let mut log = Vec::new();
        assert_eq!(prepare_uds(&[("sce_sys/uds/npbind.dat", p.as_path())], t.path(), &mut log).expect("chạy"), []);
        assert_eq!(log.len(), 1);
    }
}
