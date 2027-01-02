//! Khôi phục `sce_sys` từ máy chủ của Sony khi bản dump làm mất hoặc hỏng: tải đúng mảnh metadata `*_sc.pkg` của Content ID và
//! phiên bản ghi trong param.json (theo `versionFileUri`, hoặc địa chỉ người dùng nhập), đối chiếu rồi lấy các tệp không bị niêm
//! phong. Thư mục game chỉ được đọc: bản khôi phục nằm trong thư mục tạm và thay chỗ `sce_sys` lúc đóng gói.
//!
//! Có `param.json` thì khôi phục được; sdkVersion, firmware tối thiểu và kiểu DRM vẫn theo bản dump.

use std::{
    collections::{HashMap, HashSet},
    fs::{self, File},
    io::Write as _,
    path::{Path, PathBuf},
};

use sha2::{Digest as _, Sha256};

use super::{json::Json, param, project::write_text, rules, ucp};
use crate::{
    Error, Result,
    bytes::be32_at,
    error::IoContext as _,
    fsutil::{copy_file, create_new, create_parent, read_exact_at, safe_join, walk},
    job::JobCtx,
    net::web::{Pin, Url, Web},
    text::{format_size, hex_lower},
};

const MAX_SCE_SYS: u64 = 2 << 30;
const MAX_PIECE: u64 = 512 << 20;
const MAX_XML: u64 = 2 << 20;
const MAX_MANIFEST: u64 = 8 << 20;
const MAX_NAMES: u32 = 4 << 20;
const MAX_RECORD: u32 = 128 << 20;
const RECORD: usize = 32;

const NAME_TABLE: u32 = 0x200;
const PARAM: u32 = 0x2000;
const ENCRYPTED: u32 = 0x8000_0000;
/// Cúp và hoạt động: máy chủ trao bản mà chỉ máy PS5 mở được.
const SEALED: u32 = 0x1C00_0000;
const TROPHY: u32 = 0x1480;
const UDS: u32 = 0x14A0;

/// Máy phát metadata dùng chứng chỉ gốc riêng của Sony ("SCEI DNAS Root 05").
static PINS: [Pin; 1] = [Pin { host: "sgst.prod.dl.playstation.net", root: include_bytes!("sony_metadata_root.der") }];

/// Tên trong `sce_sys` của các mục có số cố định.
const NAMES: [(u32, &str); 27] = [
    (0x402, "nptitle.dat"),
    (0x403, "npbind.dat"),
    (0x1001, "playgo-chunk.dat"),
    (0x1004, "pronunciation.xml"),
    (0x1005, "pronunciation.sig"),
    (0x1006, "pic1.png"),
    (0x100B, "shareparam.json"),
    (0x100C, "shareoverlayimage.png"),
    (0x100D, "save_data.png"),
    (0x100E, "shareprivacyguardimage.png"),
    (0x1200, "icon0.png"),
    (0x1220, "pic0.png"),
    (0x1240, "snd0.at9"),
    (0x1260, "changeinfo/changeinfo.xml"),
    (0x1280, "icon0.dds"),
    (0x12A0, "pic0.dds"),
    (0x12C0, "pic1.dds"),
    (TROPHY, "trophy2/trophy00.ucp"),
    (UDS, "uds/uds00.ucp"),
    (PARAM, "param.json"),
    (0x2010, "playgo-hash-table.dat"),
    (0x2011, "playgo-ficm.dat"),
    (0x2020, "uds/npbind.dat"),
    (0x2021, "trophy2/npbind.dat"),
    (0x2040, "pic2.png"),
    (0x2060, "pic2.dds"),
    (0x3000, "playgo-scenario.json"),
];

/// `sce_sys` đầy đủ sau khi khôi phục.
pub(super) struct Restored {
    pub sce_sys: PathBuf,
    /// Tệp thật sự đổi: đường dẫn trong gói và tệp trên ổ.
    pub files: Vec<(String, PathBuf)>,
}

/// Khôi phục vào `work`. `url` rỗng thì theo `versionFileUri`. Không khôi phục được thì chỉ ghi nhật ký rồi trả `None`: gói vẫn
/// đóng bằng metadata của bản dump.
///
/// # Errors
/// Chỉ khi người dùng huỷ.
pub(super) fn restore(source: &Path, work: &Path, url: &str, ctx: JobCtx) -> Result<Option<Restored>> {
    match attempt(&source.join("sce_sys"), work, url.trim(), ctx) {
        Ok(restored) if restored.files.is_empty() => {
            ctx.log("Metadata của bản dump đã giống trên máy chủ, không phải khôi phục gì.");
            Ok(None)
        }
        Ok(restored) => {
            let names: Vec<_> = restored.files.iter().map(|(rel, _)| rel.trim_start_matches("sce_sys/")).collect();
            ctx.log(format!("Đã khôi phục {} tệp sce_sys: {}.", names.len(), names.join(", ")));
            Ok(Some(restored))
        }
        Err(Error::Cancelled) => Err(Error::Cancelled),
        Err(e) => {
            ctx.log(format!("! Không khôi phục được metadata: {e} Gói vẫn dùng metadata của bản dump."));
            Ok(None)
        }
    }
}

fn attempt(from: &Path, work: &Path, url: &str, ctx: JobCtx) -> Result<Restored> {
    let param_path = from.join("param.json");
    if !param_path.is_file() {
        return Err(Error::invalid("Thiếu sce_sys/param.json nên không biết phải tìm game và phiên bản nào."));
    }
    let mine = param::parse(&fs::read(&param_path).at(&param_path)?, &param_path)?;
    let need = |name: &str| mine.str_at(name).filter(|v| !v.is_empty()).ok_or_else(|| Error::invalid(format!("param.json không có {name}.")));
    let (id, version) = (need("contentId")?, need("contentVersion")?);
    let url = Url::parse(if url.is_empty() { need("versionFileUri")? } else { url })?;
    let sce_sys = work.join("sce_sys");
    copy_sce_sys(from, &sce_sys, ctx)?;
    ctx.log(format!("Tìm metadata của {id}, phiên bản {version}: {url}"));
    let web = Web { pins: &PINS, cancel: ctx.cancel };
    let piece = find_piece(&web, url, id, version)?;
    ctx.log(format!("Tải mảnh metadata: {}", piece.url));
    let path = work.join("source_sc.pkg");
    download(&web, &piece, &path)?;

    let file = File::open(&path).at(&path)?;
    let records = records(&file, id)?;
    let param = records.iter().find(|r| r.id == PARAM).filter(|r| !r.protected()).ok_or_else(|| Error::corrupt("Mảnh metadata không có param.json đọc được."))?;
    let theirs = param::parse(&param.read(&file)?, Path::new("param.json"))?;
    let same = |name: &str| mine.str_at(name) == theirs.str_at(name);
    if !same("contentId") || !same("contentVersion") || (mine.get("titleId").is_some() && !same("titleId")) {
        return Err(Error::invalid("Metadata tải về là của game hoặc phiên bản khác."));
    }

    let (mut files, mut skipped, mut seen) = (Vec::new(), Vec::new(), HashSet::new());
    for record in &records {
        ctx.cancel.check()?;
        let Some(name) = record.file_name().filter(|_| record.size > 0) else { continue };
        if !seen.insert(name.to_ascii_lowercase()) {
            return Err(Error::corrupt(format!("Mảnh metadata có hai mục {name}.")));
        }
        let target = safe_join(&sce_sys, &name)?;
        if record.protected() {
            let kept = if target.is_file() { "giữ bản của dump" } else { "bản dump cũng không có" };
            skipped.push(format!("{name} ({kept})"));
            continue;
        }
        if record.id == PARAM {
            let merged = keep_runtime(theirs.clone(), &mine);
            if merged == mine {
                continue;
            }
            write_text(&target, &(merged.to_python() + "\n"))?;
        } else {
            let data = record.read(&file)?;
            check_content(&name, &data)?;
            if fs::read(&target).is_ok_and(|old| old == data) {
                continue;
            }
            create_parent(&target)?;
            fs::write(&target, data).at(&target)?;
        }
        files.push((format!("sce_sys/{name}"), target));
    }
    if !skipped.is_empty() {
        ctx.log(format!("Máy chủ niêm phong {} mục, không lấy được: {}.", skipped.len(), skipped.join(", ")));
    }
    Ok(Restored { sce_sys, files })
}

fn copy_sce_sys(from: &Path, to: &Path, ctx: JobCtx) -> Result<()> {
    let tree = walk(from)?;
    if tree.bytes() > MAX_SCE_SYS {
        return Err(Error::invalid(format!("sce_sys lớn hơn {}, không phải metadata thường.", format_size(MAX_SCE_SYS))));
    }
    let mut buf = vec![0; 1 << 20];
    for file in tree.files {
        let (dirs, name) = file.rel.rsplit_once('/').unwrap_or(("", &file.rel));
        if rules::is_junk_file(name) || dirs.split('/').any(rules::is_junk_dir) {
            continue;
        }
        let target = safe_join(to, &file.rel)?;
        create_parent(&target)?;
        copy_file(&file.full, &target, &mut buf, ctx.cancel, |_| {})?;
    }
    Ok(())
}

/// Những gì quyết định game chạy được trên máy nào thì giữ theo bản dump.
fn keep_runtime(mut theirs: Json, mine: &Json) -> Json {
    for name in [param::SDK_VERSION, param::REQUIRED_FW, param::DRM] {
        if let Some(value) = mine.get(name) {
            theirs.set(name, value.clone());
        }
    }
    theirs
}

fn check_content(name: &str, data: &[u8]) -> Result<()> {
    let good = match rules::extension(name).to_ascii_lowercase().as_str() {
        ".png" => data.starts_with(b"\x89PNG\r\n\x1a\n"),
        ".dds" => data.starts_with(b"DDS "),
        ".json" => Json::parse(data).is_ok(),
        ".ucp" => matches!(ucp::inspect(data.to_vec()), ucp::State::Good),
        _ => true,
    };
    if good { Ok(()) } else { Err(Error::corrupt(format!("Tệp {name} trong mảnh metadata sai dạng."))) }
}

// ── tìm và tải ──

struct Piece {
    url: Url,
    /// Cỡ và SHA-256 ghi trong manifest.
    expect: Option<(u64, String)>,
}

/// `versionFileUri` là XML các phiên bản → manifest JSON → mảnh `*_sc.pkg`. Địa chỉ nhập tay có thể là bất kỳ chặng nào.
fn find_piece(web: &Web, mut url: Url, id: &str, version: &str) -> Result<Piece> {
    if url.ends_with("_sc.pkg") {
        return Ok(Piece { url, expect: None });
    }
    if url.ends_with(".xml") {
        let xml = web.small(&url, MAX_XML)?;
        url = url.join(&manifest_of(&String::from_utf8_lossy(&xml), id, version)?)?;
    }
    let bad = |why: &str| Error::corrupt(format!("Manifest của Sony sai dạng: {why}."));
    let manifest = Json::parse(&web.small(&url, MAX_MANIFEST)?).map_err(|why| bad(&why))?;
    let mut found = Vec::new();
    for piece in manifest.get("pieces").and_then(Json::as_arr).ok_or_else(|| bad("không có danh sách mảnh"))? {
        let link = url.join(piece.str_at("url").ok_or_else(|| bad("mảnh không có địa chỉ"))?)?;
        if link.ends_with("_sc.pkg") {
            found.push((link, piece));
        }
    }
    let [(link, piece)] = found.as_slice() else { return Err(bad("phải có đúng một mảnh _sc.pkg")) };
    let sha = piece.str_at("hashValue").filter(|h| h.len() == 64 && h.bytes().all(|b| b.is_ascii_hexdigit())).ok_or_else(|| bad("thiếu SHA-256"))?;
    let size = piece.get("fileSize").and_then(Json::as_int).and_then(|n| u64::try_from(n).ok()).filter(|n| (1..=MAX_PIECE).contains(n)).ok_or_else(|| bad("cỡ mảnh"))?;
    Ok(Piece { url: link.clone(), expect: Some((size, sha.to_ascii_lowercase())) })
}

fn manifest_of(xml: &str, id: &str, version: &str) -> Result<String> {
    let bad = |why: String| Error::invalid(format!("Danh sách phiên bản của Sony không dùng được: {why}."));
    let document = roxmltree::Document::parse(xml.trim_start_matches('\u{feff}')).map_err(|e| bad(e.to_string()))?;
    let packages: Vec<_> = document
        .descendants()
        .filter(|n| n.tag_name().name() == "app_tag" && n.attribute("content_id") == Some(id))
        .flat_map(|n| n.children())
        .filter(|n| n.tag_name().name() == "package")
        .collect();
    let mut matching = packages.iter().filter(|n| n.attribute("content_ver") == Some(version));
    let (Some(package), None) = (matching.next(), matching.next()) else {
        let offered: Vec<_> = packages.iter().filter_map(|n| n.attribute("content_ver")).collect();
        let offered = if offered.is_empty() { "không có bản nào".to_owned() } else { format!("chỉ có {}", offered.join(", ")) };
        return Err(bad(format!("không có phiên bản {version} của game này, {offered}. Có địa chỉ manifest hoặc _sc.pkg của đúng phiên bản thì nhập vào")));
    };
    package.attribute("manifest_url").map(str::to_owned).ok_or_else(|| bad("thiếu địa chỉ manifest".into()))
}

fn download(web: &Web, piece: &Piece, to: &Path) -> Result<()> {
    let mut file = create_new(to)?;
    let (mut hash, mut done) = (Sha256::new(), 0);
    web.get(&piece.url, piece.expect.as_ref().map_or(MAX_PIECE, |e| e.0), |block, _| {
        hash.update(block);
        done += block.len() as u64;
        file.write_all(block).at(to)
    })?;
    match &piece.expect {
        Some((size, sha)) if *size != done || *sha != hex_lower(&hash.finalize()) => Err(Error::corrupt("Mảnh metadata tải về không khớp cỡ hoặc SHA-256 của manifest.")),
        _ => Ok(()),
    }
}

// ── mảnh _sc.pkg ──

struct Record {
    id: u32,
    flags: u32,
    at: u32,
    size: u32,
    /// Tên ghi trong bảng tên của gói.
    name: Option<String>,
}

impl Record {
    /// Mục chỉ máy PS5 đọc được.
    fn protected(&self) -> bool {
        self.flags & ENCRYPTED != 0 || (matches!(self.id, TROPHY | UDS) && self.flags & SEALED == SEALED)
    }

    fn file_name(&self) -> Option<String> {
        if let Some((_, name)) = NAMES.iter().find(|(id, _)| *id == self.id) {
            return Some((*name).to_owned());
        }
        // Ảnh, nhạc và ghi chú cập nhật theo ngôn ngữ, ảnh chia sẻ: tên nằm trong bảng tên.
        let named = matches!(self.id, 0x1201..=0x121F | 0x1241..=0x125F | 0x1261..=0x127F | 0x1281..=0x129F | 0x12C1..=0x12DF | 0x3010..=0x308F);
        self.name.as_ref().filter(|_| named).map(|n| n.replace('\\', "/").trim_start_matches("sce_sys/").to_owned())
    }

    fn read(&self, file: &File) -> Result<Vec<u8>> {
        if self.size > MAX_RECORD {
            return Err(Error::corrupt(format!("Mục {:#x} của mảnh metadata quá lớn.", self.id)));
        }
        let mut data = vec![0; self.size as usize];
        read_exact_at(file, &mut data, u64::from(self.at)).map_err(|_| Error::corrupt("Mảnh metadata bị cụt."))?;
        Ok(data)
    }
}

fn records(file: &File, id: &str) -> Result<Vec<Record>> {
    let bad = |why: &str| Error::corrupt(format!("Mảnh metadata sai dạng: {why}."));
    let mut head = [0; 128];
    read_exact_at(file, &mut head, 0).map_err(|_| bad("quá ngắn"))?;
    if !head.starts_with(b"\x7FCNT") {
        return Err(bad("không có header CNT"));
    }
    if head[0x40..0x70].split(|b| *b == 0).next() != Some(id.as_bytes()) {
        return Err(Error::invalid("Mảnh metadata tải về là của game khác."));
    }
    let count = be32_at(&head, 0x10) as usize;
    if !(1..=0x1_0000).contains(&count) {
        return Err(bad("số mục"));
    }
    let mut table = vec![0; count * RECORD];
    read_exact_at(file, &mut table, u64::from(be32_at(&head, 0x18))).map_err(|_| bad("bảng mục nằm ngoài tệp"))?;
    let raw = table.as_chunks::<RECORD>().0;
    let mut list: Vec<_> = raw.iter().map(|r| Record { id: be32_at(r, 0), flags: be32_at(r, 8), at: be32_at(r, 16), size: be32_at(r, 20), name: None }).collect();
    let by_id: HashMap<_, _> = list.iter().map(|r| (r.id, r)).collect();
    if by_id.len() != list.len() {
        return Err(bad("có hai mục trùng số"));
    }
    let names = match by_id.get(&NAME_TABLE) {
        Some(r) if r.size > MAX_NAMES => return Err(bad("bảng tên quá lớn")),
        Some(r) => r.read(file)?,
        None => Vec::new(),
    };
    for (record, raw) in list.iter_mut().zip(raw) {
        let at = be32_at(raw, 4) as usize;
        record.name = names.get(at..).filter(|n| at != 0 && !n.is_empty()).and_then(|n| n.split(|b| *b == 0).next()).map(|n| String::from_utf8_lossy(n).into_owned());
    }
    Ok(list)
}

#[cfg(test)]
mod tests {
    use std::sync::Mutex;

    use super::*;
    use crate::{
        job::{CancelToken, Progress},
        net::web::tests::{page, serve},
    };

    const ID: &str = "EP9999-PPSA99993_00-PSVIETHOAMETA000";
    const CHANGES: &[u8] = b"<?xml version=\"1.0\"?><changeinfo/>";

    fn param(title: &str, sdk: &str, version: &str, uri: &str) -> Vec<u8> {
        format!(
            r#"{{"contentId":"{ID}","contentVersion":"{version}","titleId":"PPSA99993","sdkVersion":"{sdk}","versionFileUri":"{uri}","localizedParameters":{{"defaultLanguage":"en-US","en-US":{{"titleName":"{title}"}}}}}}"#
        )
        .into_bytes()
    }

    fn icon(tail: u8) -> Vec<u8> {
        [b"\x89PNG\r\n\x1a\n".as_slice(), &[tail; 40]].concat()
    }

    /// Mảnh metadata giống `_sc.pkg` của Sony: header CNT, bảng mục 32 byte, rồi nội dung.
    fn piece(id: &str, items: &[(u32, u32, &str, &[u8])]) -> Vec<u8> {
        let mut names = vec![0];
        let mut table = Vec::new();
        let mut body = Vec::new();
        let start = 0x100 + (items.len() + 1) * RECORD;
        let size: usize = items.iter().map(|i| i.3.len()).sum();
        let mut add = |id: u32, name: usize, flags: u32, at: usize, len: usize| {
            for n in [id, u32::try_from(name).expect("cỡ"), flags, 0, u32::try_from(at).expect("cỡ"), u32::try_from(len).expect("cỡ"), 0, 0] {
                table.extend(n.to_be_bytes());
            }
        };
        for (id, flags, name, data) in items {
            let named = if name.is_empty() { 0 } else { names.len() };
            if named > 0 {
                names.extend(name.bytes().chain([0]));
            }
            add(*id, named, *flags, start + body.len(), data.len());
            body.extend_from_slice(data);
        }
        add(NAME_TABLE, 0, 0, start + size, names.len());
        let mut out = vec![0; 0x100];
        out[..4].copy_from_slice(b"\x7FCNT");
        out[0x10..0x14].copy_from_slice(&u32::try_from(items.len() + 1).expect("cỡ").to_be_bytes());
        out[0x18..0x1C].copy_from_slice(&0x100_u32.to_be_bytes());
        out[0x40..0x40 + id.len()].copy_from_slice(id.as_bytes());
        [out, table, body, names].concat()
    }

    fn good_piece() -> Vec<u8> {
        piece(
            ID,
            &[
                (PARAM, 0, "", &param("Tên trên máy chủ", "0x0500000000000000", "01.000.000", "https://x/y.xml")),
                (0x1200, 0, "", &icon(7)),
                (0x1201, 0, "icon0_01.png", &icon(8)),
                (0x1260, 0, "", CHANGES),
                (0x1001, 0, "", b"bang chunk"),
                (TROPHY, SEALED, "", &[1; 64]),
                (0x403, ENCRYPTED, "", &[1; 64]),
                (0x9999, 0, "la.bin", b"muc la"),
            ],
        )
    }

    /// Đủ ba chặng của Sony; `sha` thay SHA-256 ghi trong manifest.
    fn sony(piece: &[u8], sha: Option<&str>) -> String {
        let sha = sha.map_or_else(|| hex_lower(&Sha256::digest(piece)).to_ascii_uppercase(), str::to_owned);
        serve(|base| {
            let package = format!(r#"<package content_ver="01.000.000" manifest_url="{base}/m/manifest.json?a=1"/>"#);
            let xml = format!(r#"<?xml version="1.0"?><titlepatch><tag><app_tag content_id="{ID}"><package content_ver="01.002.000"/>{package}</app_tag></tag></titlepatch>"#);
            let manifest =
                format!(r#"{{"pieces":[{{"url":"{base}/m/x_0.pkg","hashValue":"","fileSize":1}},{{"url":"x_sc.pkg","hashValue":"{sha}","fileSize":{}}}]}}"#, piece.len());
            vec![("/v.xml", page(xml.as_bytes())), ("/m/manifest.json?a=1", page(manifest.as_bytes())), ("/m/x_sc.pkg", page(piece))]
        })
    }

    struct Game(tempfile::TempDir, Mutex<Vec<String>>);

    impl Game {
        fn new(version: &str, uri: &str) -> Self {
            let game = Self(tempfile::tempdir().expect("tạm"), Mutex::default());
            let sys = game.0.path().join("game/sce_sys");
            fs::create_dir_all(sys.join("trophy2")).expect("mkdir");
            for (name, data) in
                [("param.json", param("Tên của dump", "0x0450000000000000", version, uri)), ("icon0.png", icon(0)), ("keystone", vec![1; 96]), ("trophy2/trophy00.ucp", vec![2; 9])]
            {
                fs::write(sys.join(name), data).expect("ghi");
            }
            game
        }

        fn restore(&self, url: &str) -> Option<Restored> {
            let ctx = JobCtx { cancel: &CancelToken::new(), on_progress: &|_: Progress| {}, on_log: &|line| self.1.lock().expect("khoá").push(line.to_owned()) };
            restore(&self.0.path().join("game"), &self.0.path().join("work"), url, ctx).expect("không huỷ")
        }

        fn log(&self) -> String {
            self.1.lock().expect("khoá").join("\n")
        }

        fn sources(&self) -> Vec<(String, Vec<u8>)> {
            walk(&self.0.path().join("game")).expect("duyệt").files.into_iter().map(|f| (f.rel, fs::read(f.full).expect("đọc"))).collect()
        }
    }

    #[test]
    fn lost_files_come_back_and_the_game_folder_stays_untouched() {
        let base = sony(&good_piece(), None);
        let game = Game::new("01.000.000", &format!("{base}/v.xml"));
        let before = game.sources();
        let restored = game.restore("").unwrap_or_else(|| panic!("{}", game.log()));
        let names: Vec<_> = restored.files.iter().map(|f| f.0.as_str()).collect();
        assert_eq!(names, ["sce_sys/param.json", "sce_sys/icon0.png", "sce_sys/icon0_01.png", "sce_sys/changeinfo/changeinfo.xml", "sce_sys/playgo-chunk.dat"]);
        let read = |name: &str| fs::read(restored.sce_sys.join(name)).expect("đọc");
        assert_eq!((read("icon0.png"), read("changeinfo/changeinfo.xml")), (icon(7), CHANGES.to_vec()));
        // Tệp không khôi phục vẫn có mặt để đọc cùng chỗ.
        assert_eq!((read("keystone").len(), read("trophy2/trophy00.ucp")), (96, vec![2; 9]));
        let param = param::parse(&read("param.json"), Path::new("p")).expect("json");
        assert_eq!(param.get("localizedParameters").and_then(|l| l.get("en-US")).and_then(|l| l.str_at("titleName")), Some("Tên trên máy chủ"));
        assert_eq!(param.str_at("sdkVersion"), Some("0x0450000000000000"), "SDK phải theo bản dump");
        assert!(game.log().contains("trophy2/trophy00.ucp (giữ bản của dump), npbind.dat (bản dump cũng không có)"), "{}", game.log());
        assert_eq!(game.sources(), before);
    }

    #[test]
    fn a_manifest_or_a_piece_can_be_given_directly() {
        for path in ["m/manifest.json?a=1", "m/x_sc.pkg", "v.xml"] {
            let base = sony(&good_piece(), None);
            let game = Game::new("01.000.000", "");
            assert!(game.restore(&format!(" {base}/{path} ")).is_some(), "{path}: {}", game.log());
        }
    }

    #[test]
    fn anything_that_does_not_match_leaves_the_dump_as_it_is() {
        let other_param = piece(ID, &[(PARAM, 0, "", &param("x", "0", "01.009.000", ""))]);
        let bad_image = piece(ID, &[(PARAM, 0, "", &param("x", "0", "01.000.000", "")), (0x1200, 0, "", b"khong phai anh")]);
        let escaping = piece(ID, &[(PARAM, 0, "", &param("x", "0", "01.000.000", "")), (0x1201, 0, "../../ra.png", &icon(1))]);
        let zeros = "0".repeat(64);
        let cases = [
            ("01.000.000", good_piece(), Some(zeros.as_str()), "v.xml", "SHA-256"),
            ("01.005.000", good_piece(), None, "v.xml", "không có phiên bản 01.005.000 của game này, chỉ có 01.002.000, 01.000.000"),
            ("01.000.000", piece("EP9999-PPSA99994_00-PSVIETHOAMETA000", &[(PARAM, 0, "", b"{}")]), None, "v.xml", "game khác"),
            ("01.000.000", other_param, None, "v.xml", "phiên bản khác"),
            ("01.000.000", bad_image, None, "v.xml", "icon0.png"),
            ("01.000.000", escaping, None, "v.xml", "không an toàn"),
            ("01.000.000", b"\x7FCNT".to_vec(), None, "m/x_sc.pkg", "quá ngắn"),
            ("01.000.000", good_piece(), None, "khong-co.xml", "HTTP 404"),
        ];
        for (version, piece, sha, path, why) in cases {
            let base = sony(&piece, sha);
            let game = Game::new(version, &format!("{base}/{path}"));
            assert!(game.restore("").is_none(), "{why}");
            assert!(game.log().contains(why) && game.log().contains("! Không khôi phục được"), "{why}: {}", game.log());
            assert!(!game.0.path().join("ra.png").exists());
        }
        let game = Game::new("01.000.000", "");
        assert!(game.restore("").is_none() && game.log().contains("versionFileUri"));
    }
}
