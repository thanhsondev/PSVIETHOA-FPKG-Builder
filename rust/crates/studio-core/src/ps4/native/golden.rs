//! Gói đóng ra phải giống từng byte gói của `orbis-pub-cmd` 3.87. Bản tham chiếu (`golden.json`, chỉ có mã băm và số liệu) do chính chương trình đó tạo
//! từ các nguồn tổng hợp dưới đây; không có dữ liệu game nào.
#![expect(clippy::cast_possible_truncation, reason = "dữ liệu thử nghiệm cố định")]

use std::{collections::BTreeMap, io::Write as _};

use super::*;
use crate::{
    bytes::{be32_at, be64_at, put_u16, put_u32, put_u64, u32_at, u64_at},
    job::CancelToken,
    ps4::sfo::{Format, Sfo},
};

const ID: &str = "UP0000-CUSA00001_00-PSVIETHOATEST000";
const PASSCODE: &str = "00000000000000000000000000000000";
const TIME: i64 = 1_767_355_200;

#[derive(serde::Deserialize)]
struct Golden {
    seed: String,
    parts: BTreeMap<String, String>,
}

static GOLDEN: LazyLock<HashMap<String, Golden>> = LazyLock::new(|| serde_json::from_str(include_str!("golden.json")).expect("JSON"));

/// Byte ngẫu nhiên lặp lại được.
fn noise(length: usize, seed: u32) -> Vec<u8> {
    let mut state = seed.wrapping_mul(2_654_435_761).wrapping_add(1);
    let next = |_| {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        (state >> 11) as u8
    };
    (0..length).map(next).collect()
}

/// Chữ thường nén được khoảng 2,5 lần.
fn text(length: usize, seed: u32) -> Vec<u8> {
    let noise = noise(length + 4096, seed);
    let word = |i: usize| (0..2 + usize::from(noise[i] % 8)).map(|k| b'a' + noise[256 + i * 8 + k] % 26).chain(*b" ").collect::<Vec<_>>();
    let words: Vec<_> = (0..256).map(word).collect();
    noise[3000..].iter().flat_map(|n| words[usize::from(*n)].clone()).take(length).collect()
}

fn sfo(category: &str, app_version: &str) -> Vec<u8> {
    let mut sfo = Sfo { entries: Vec::new() };
    let mut text = |key: &str, value: &str, room: usize| sfo.put(key, Format::Text, [value.as_bytes(), &[0]].concat(), room);
    for (key, value, room) in
        [("CATEGORY", category, 4), ("CONTENT_ID", ID, 48), ("FORMAT", "obs", 4), ("TITLE", "PSVIETHOA Test", 128), ("TITLE_ID", &ID[7..16], 12), ("VERSION", "01.00", 8)]
    {
        text(key, value, room);
    }
    let mut numbers = vec![("ATTRIBUTE", 0u32)];
    if category != "ac" {
        text("APP_VER", app_version, 8);
        numbers.extend([("APP_TYPE", 1), ("DOWNLOAD_DATA_SIZE", 0), ("PARENTAL_LEVEL", 1), ("SYSTEM_VER", 0)]);
    }
    numbers.into_iter().for_each(|(key, value)| sfo.put(key, Format::Integer, value.to_le_bytes().to_vec(), 4));
    sfo.to_bytes()
}

/// PNG RGB 8 bit, dữ liệu để nguyên không nén.
fn png(width: usize, height: usize, seed: usize) -> Vec<u8> {
    let mut raw = Vec::with_capacity(height * (1 + width * 3));
    for y in 0..height {
        raw.push(0);
        for x in 0..width {
            raw.push((x * (seed + 1) / 3 + (y >> 2)) as u8);
            raw.push((((x >> 3) ^ (y >> 3)) * 9 + seed) as u8);
            raw.push((y * (seed + 2) / 5 + (((x * y) >> 7) & 31)) as u8);
        }
    }
    let mut packed = vec![0x78, 0x01];
    let count = raw.len().div_ceil(65535);
    for (i, part) in raw.chunks(65535).enumerate() {
        packed.push(u8::from(i + 1 == count));
        packed.extend((part.len() as u16).to_le_bytes());
        packed.extend((!(part.len() as u16)).to_le_bytes());
        packed.extend(part);
    }
    packed.extend(deflate::adler32(&raw).to_be_bytes());
    let mut out = b"\x89PNG\r\n\x1a\n".to_vec();
    let head = [&(width as u32).to_be_bytes()[..], &(height as u32).to_be_bytes(), &[8, 2, 0, 0, 0]].concat();
    for (kind, body) in [(b"IHDR", &head), (b"IDAT", &packed), (b"IEND", &Vec::new())] {
        out.extend((body.len() as u32).to_be_bytes());
        let typed = [&kind[..], body].concat();
        out.extend(&typed);
        out.extend(crc32fast::hash(&typed).to_be_bytes());
    }
    out
}

/// ELF PS4 chưa ký: mã là byte ngẫu nhiên, có process / module param và khối phiên bản SDK.
fn elf(seed: u32, sdk: u32, library: bool) -> Vec<u8> {
    const TEXT: usize = 0x20000;
    const DATA: usize = 0x6000;
    const TEXT_AT: usize = 0x4000;
    const DATA_AT: usize = TEXT_AT + TEXT;
    const DYNAMIC_AT: usize = DATA_AT + DATA;
    const COMMENT_AT: usize = DYNAMIC_AT + 0x1000;
    const VERSION_AT: usize = COMMENT_AT + 0x40;
    let names: &[&str] = if library { &["libtest"] } else { &["crt1", "libkernel_stub_weak"] };
    let version: Vec<u8> = names.iter().flat_map(|n| [&[n.len() as u8 + 5], n.as_bytes(), b":", &sdk.to_be_bytes()].concat()).collect();
    let mut elf = vec![0u8; VERSION_AT];
    let address: u64 = if library { 0 } else { 0x40_0000 };
    elf[..8].copy_from_slice(&[0x7F, 0x45, 0x4C, 0x46, 2, 1, 1, 9]);
    put_u16(&mut elf, 16, if library { 0xFE18 } else { 0xFE00 });
    put_u16(&mut elf, 18, 62);
    put_u32(&mut elf, 20, 1);
    put_u64(&mut elf, 24, address + 0x10);
    put_u64(&mut elf, 32, 0x40);
    put_u16(&mut elf, 52, 0x40);
    put_u16(&mut elf, 54, 0x38);
    let data = address + TEXT as u64;
    let segments = [
        (1, 5, TEXT_AT, address, TEXT, TEXT, 0x4000),
        (1, 6, DATA_AT, data, DATA, DATA + 0x100, 0x4000),
        (if library { 0x6100_0002 } else { 0x6100_0001 }, 4, DATA_AT, data, 0x28, 0x28, 8),
        (0x6100_0000, 4, DYNAMIC_AT, 0, 0x1000, 0, 0x10),
        (0x6FFF_FF00, 0, COMMENT_AT, 0, 0x40, 0, 0x10),
        (0x6FFF_FF01, 0, VERSION_AT, 0, version.len(), 0, 0x10),
    ];
    put_u16(&mut elf, 56, segments.len() as u16);
    for (i, (kind, flags, at, address, size, memory, align)) in segments.into_iter().enumerate() {
        let row = 0x40 + 0x38 * i;
        put_u32(&mut elf, row, kind);
        put_u32(&mut elf, row + 4, flags);
        for (n, value) in [at as u64, address, address, size as u64, memory as u64, align].into_iter().enumerate() {
            put_u64(&mut elf, row + 8 + 8 * n, value);
        }
    }
    elf[TEXT_AT..DATA_AT].copy_from_slice(&noise(TEXT, seed));
    elf[DATA_AT..DATA_AT + DATA / 2].copy_from_slice(&noise(DATA / 2, seed + 1));
    put_u64(&mut elf, DATA_AT, 0x28);
    put_u32(&mut elf, DATA_AT + 8, if library { 0x3C13_F4BF } else { 0x4942_524F });
    put_u32(&mut elf, DATA_AT + 12, 1);
    put_u64(&mut elf, DATA_AT + 16, u64::from(sdk));
    elf[DYNAMIC_AT..COMMENT_AT].copy_from_slice(&noise(0x1000, seed + 2));
    elf[COMMENT_AT..COMMENT_AT + 4].copy_from_slice(b"PATH");
    elf.extend(version);
    elf
}

fn program(seed: u32, sdk: u32) -> Vec<u8> {
    elf(seed, sdk, false)
}

const SDK505: u32 = 0x0505_0001;
const SDK1150: u32 = 0x1150_8001;

struct Case {
    dir: PathBuf,
    kind: Kind,
    full: bool,
    base: Option<PathBuf>,
    chunk_info: Option<&'static str>,
    files: Vec<(String, PathBuf, Option<&'static str>, bool)>,
    directories: Vec<String>,
}

impl Case {
    fn new(dir: &Path, name: &str, kind: Kind, full: bool) -> Self {
        let dir = dir.join(name);
        fs::create_dir_all(&dir).expect("mkdir");
        Self { dir, kind, full, base: None, chunk_info: None, files: Vec::new(), directories: Vec::new() }
    }

    fn put(mut self, target: &str, data: &[u8], chunks: Option<&'static str>, compress: bool) -> Self {
        let path = self.dir.join(format!("{:05}", self.files.len()));
        fs::write(&path, data).expect("ghi");
        self.files.push((target.to_owned(), path, chunks, compress));
        self
    }

    fn add(self, target: &str, data: &[u8]) -> Self {
        self.put(target, data, None, true)
    }

    fn metadata(self, category: &str, app_version: &str) -> Self {
        let keystone = b"keystone\x02\x00\x01".iter().copied().chain([0; 21]).chain(noise(64, 7)).collect::<Vec<_>>();
        let mut bind = vec![0u8; 532];
        bind[..32].copy_from_slice(&[0xD2, 0x94, 0xA0, 0x18, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 2, 0x14, 0, 0, 0, 0, 0, 0, 1, 0x80, 0, 0, 0, 0, 0, 0, 0, 1]);
        let mut title = vec![0u8; 160];
        title[..4].copy_from_slice(b"NPTD");
        title[7] = 0x80;
        title[0x10..0x1C].copy_from_slice(b"CUSA00001_00");
        title[0x20..].copy_from_slice(&noise(128, 40));
        let mut case = self.add("sce_sys/icon0.png", &png(512, 512, 4)).add("sce_sys/param.sfo", &sfo(category, app_version));
        if category == "gd" {
            case = case.add("sce_sys/keystone", &keystone);
        }
        if category == "ac" { case } else { case.add("sce_sys/npbind.dat", &bind).add("sce_sys/nptitle.dat", &title) }
    }

    fn pack(mut self, name: &str, pending_limit: u64) -> PathBuf {
        let seed = &GOLDEN[name].seed;
        let seed: Vec<u8> = (0..seed.len() / 2).map(|i| u8::from_str_radix(&seed[2 * i..2 * i + 2], 16).expect("hex")).collect();
        self.files.sort_by_key(|f| f.0.to_ascii_uppercase());
        for (target, ..) in &self.files {
            self.directories.extend(Path::new(target).ancestors().skip(1).filter_map(Path::to_str).filter(|p| !p.is_empty()).map(str::to_owned));
        }
        let playgo = self.chunk_info.map_or_else(PlayGo::default, |info| PlayGo::parse(info).expect("PlayGo"));
        let source =
            |(target, path, chunks, compress): (String, PathBuf, Option<&str>, bool)| SourceFile { target, path, chunks: playgo.file_chunks(chunks).expect("chunk"), compress };
        let files = self.files.into_iter().map(source).collect();
        let dlc = matches!(self.kind, Kind::AddContent | Kind::AddContentNoData);
        let project = Project {
            kind: self.kind,
            content_id: ID,
            passcode: PASSCODE,
            unix_time: TIME,
            created: "c_date=20260102".into(),
            storage_type: match self.kind {
                Kind::Application => "digital50",
                Kind::Patch => "digital25",
                _ => "",
            },
            app_type: (!dlc).then_some(1),
            entitlement_key: dlc.then(|| std::array::from_fn(|i| i as u8 * 0x11)),
            base: self.base.as_deref(),
            playgo,
            files,
            directories: self.directories,
            full_digest: self.full,
            seed: Some(seed.try_into().unwrap_or_default()),
            pending_limit,
        };
        let out = self.dir.join(format!("{name}-{pending_limit}.pkg"));
        let ctx = JobCtx { cancel: &CancelToken::new(), on_progress: &|_| {}, on_log: &|_| {} };
        build(project, &out, 4, ctx).unwrap_or_else(|e| panic!("{name}: {e}"));
        out
    }
}

/// Những phần khác với gói của Sony, mỗi phần một dòng.
fn differences(name: &str, package: &Path) -> Vec<String> {
    let data = fs::read(package).expect("đọc gói");
    let hex = |b: &[u8]| crate::text::hex_lower(b);
    let sha = |b: &[u8]| hex(&seal::sha256(b));
    let mut parts = BTreeMap::from([("package.sha256".to_owned(), sha(&data)), ("package.bytes".to_owned(), data.len().to_string())]);
    for (field, at, size) in [
        ("flags", 0x04, 4),
        ("entry_count", 0x10, 4),
        ("entry_table", 0x18, 4),
        ("system_entries_size", 0x1C, 4),
        ("body_offset", 0x20, 8),
        ("body_size", 0x28, 8),
        ("content_type", 0x74, 4),
        ("content_flags", 0x78, 4),
        ("promote_size", 0x7C, 4),
        ("version_date", 0x80, 4),
        ("version_hash", 0x84, 4),
        ("referable_blocks", 0x88, 16),
        ("pfs_flags", 0x408, 8),
        ("pfs_offset", 0x410, 8),
        ("pfs_size", 0x418, 8),
        ("mount_size", 0x428, 8),
        ("package_size", 0x430, 8),
        ("pfs_signed_size", 0x438, 4),
        ("pfs_cache_size", 0x43C, 4),
        ("pfs_image_digest", 0x440, 32),
        ("pfs_signed_digest", 0x460, 32),
        ("body_digest", 0x160, 32),
        ("digest_table_hash", 0x140, 32),
        ("header_digest", 0xFE0, 32),
    ] {
        parts.insert(format!("header.{field}"), hex(&data[at..at + size]));
    }
    parts.insert("header.signature".into(), sha(&data[0x1000..0x1100]));
    for row in data[be32_at(&data, 0x18) as usize..].chunks(32).take(be32_at(&data, 0x10) as usize) {
        let [id, flags, offset, size] = [0, 8, 16, 20].map(|at| be32_at(row, at));
        let stored = if flags & 0x8000_0000 != 0 { size.next_multiple_of(16) } else { size };
        let line = format!("flags {flags:08x} offset {offset:x} size {size:x} sha256 {}", sha(&data[offset as usize..][..stored as usize]));
        parts.insert(format!("entry.{id:04x}"), line);
    }
    let pfs = be64_at(&data, 0x410) as usize;
    if pfs > 0 {
        parts.insert("outer.superblock".into(), sha(&data[pfs..pfs + BLOCK]));
        let ekpfs = crate::package::crypto::passcode_key(seal::sha256, ID, PASSCODE, 1);
        let seed = data[pfs + 0x370..pfs + 0x380].try_into().expect("hạt giống");
        let keys = OuterKeys::new(&ekpfs, seed, be64_at(&data, 0x408) >> 61 & 1 == 1);
        let mut plain = data[pfs..].to_vec();
        keys.decrypt(0, &mut plain);
        let inodes = &plain[BLOCK..2 * BLOCK];
        parts.insert("outer.inodes".into(), sha(inodes));
        let image = &plain[u32_at(inodes, 3 * 0x2C8 + 0x64 + 32) as usize * BLOCK..];
        parts.insert("pfsc.header".into(), hex(&image[..0x30]));
        let count = u64_at(image, 0x28) as usize / BLOCK;
        parts.insert("pfsc.table".into(), format!("{count} blocks {}", sha(&image[0x400..0x408 + 8 * count])));
    }
    let golden = &GOLDEN[name].parts;
    let own = parts.iter().filter(|(key, value)| golden.get(*key) != Some(value)).map(|(key, value)| format!("{key}: {value} ≠ {:?}", golden.get(key)));
    let missing = golden.keys().filter(|k| (k.starts_with("entry.") || k.starts_with("header.")) && !parts.contains_key(*k)).map(|k| format!("thiếu {k}"));
    own.chain(missing).collect()
}

fn check(name: &str, case: Case) {
    let package = case.pack(name, PENDING_LIMIT);
    let wrong = differences(name, &package);
    assert!(wrong.is_empty(), "{name}:\n{}", wrong.join("\n"));
}

fn game(dir: &Path, name: &str, full: bool) -> Case {
    Case::new(dir, name, Kind::Application, full).metadata("gd", "01.00")
}

fn patch(dir: &Path, name: &str, full: bool, base: PathBuf) -> Case {
    Case { base: Some(base), ..Case::new(dir, name, Kind::Patch, full).metadata("gp", "01.01") }
}

fn update_base(dir: &Path) -> Case {
    game(dir, "update-base", true).add("eboot.bin", &program(1, SDK505)).add("a.bin", &noise(900_000, 2)).add("moved.bin", &noise(400_000, 3)).add("t.txt", &text(1_500_000, 4))
}

fn old(dir: &Path) -> Case {
    game(dir, "base-old", true).add("eboot.bin", &noise(4096, 1)).add("data/a.txt", &text(200_000, 2))
}

fn blocks(dir: &Path) -> Case {
    game(dir, "base-blocks", true)
        .add("eboot.bin", &program(1, 0x0250_0001))
        .add("empty.bin", &[])
        .add("b65535.bin", &text(65535, 4))
        .add("b65536.bin", &text(65536, 5))
        .add("b65537.bin", &text(65537, 6))
        .add("noise.bin", &noise(200_000, 7))
        .add("zero.bin", &[0; 300_000])
        .add("limit.bin", &[noise(61_300, 8), vec![0; 4236]].concat())
        .put("stored.txt", &text(100_000, 9), None, false)
}

/// Tệp thưa hơn 4 GiB: số khối vượt 16 bit, hai cấp bảng, nhiều bản ghi discmap.
fn huge(dir: &Path) -> Case {
    let mut case = game(dir, "base-over-4gib", false).add("eboot.bin", &program(1, SDK505));
    let path = case.dir.join("huge");
    File::create(&path).expect("tạo").flush().expect("ghi");
    std::process::Command::new("fsutil").args(["sparse", "setflag"]).arg(&path).output().expect("fsutil");
    fs::OpenOptions::new().write(true).open(&path).expect("mở").set_len((4 << 30) + 1).expect("nới");
    case.files.push(("huge.bin".into(), path, None, true));
    case
}

#[test]
fn games_match_sonys_tool() {
    let t = tempfile::tempdir().expect("tạm");
    let dir = t.path();
    std::thread::scope(|scope| {
        scope.spawn(|| check("base-old", old(dir)));
        scope.spawn(|| check("base-blocks", blocks(dir)));
        scope.spawn(|| check("base-over-4gib", huge(dir)));
        scope.spawn(|| {
            let case = game(dir, "base-sdk505", false)
                .add("eboot.bin", &program(1, SDK505))
                .add("sce_module/libc.prx", &elf(5, SDK505, true))
                .add("sce_sys/pic1.png", &png(1920, 1080, 3))
                .add("sce_sys/pic1_00.png", &png(1920, 1080, 6))
                .add("sce_sys/icon0_22.png", &png(512, 512, 9))
                .add("data/a.txt", &text(700_000, 2))
                .add("data/b.bin", &noise(300_000, 3));
            check("base-sdk505", case);
        });
        // Nhiều tệp nhỏ, thư mục sâu và rỗng, một thư mục vượt quá một khối, hai đường dẫn trùng băm.
        scope.spawn(|| {
            let mut case =
                game(dir, "base-many", true).add("eboot.bin", &program(1, SDK1150)).add("A_", &[1]).add("B@", &[2, 2]).add("d1/d2/d3/d4/d5/d6/d7/deep.txt", &text(5000, 3));
            case.directories = vec!["empty".into(), "empty/inside".into()];
            let case = (0..2300).fold(case, |case, i| case.add(&format!("many/file_{i:05}.dat"), &noise(16 + i % 40, i as u32 + 100)));
            check("base-many", case);
        });
        // Bảng inode và bảng đường dẫn nén ra hơn một khối. Thư mục g0 có các mục 32 byte lấp vừa khít một khối.
        scope.spawn(|| {
            let mut case = game(dir, "base-directories", false).add("eboot.bin", &program(1, SDK505));
            case.directories = (0..6000).map(|i| format!("g{}/dir_{:05x}", if i < 5000 { 0 } else { i % 7 }, i * 7919 % 100_003)).collect();
            check("base-directories", case);
        });
        // Dấu cách, ký tự lạ được phép, tên dài nhất.
        scope.spawn(|| {
            let long = "n".repeat(251) + ".bin";
            let names = ["a b/c d.bin", "x#y!$%&'()+,-=@[]^_`{}~.bin", &long, "UPPER/lower.TXT", "upper2/LOWER.txt", ".hidden", "end."];
            let case = game(dir, "base-names", true).add("eboot.bin", &program(1, SDK505));
            check("base-names", names.iter().zip(1..).fold(case, |case, (name, i)| case.add(name, &[i])));
        });
        scope.spawn(|| {
            let mut case = game(dir, "base-chunks", true)
                .add("eboot.bin", &program(1, SDK505))
                .put("c1.bin", &noise(300_000, 2), Some("1"), true)
                .put("c2.txt", &text(300_000, 3), Some("2"), true)
                .put("c23.bin", &noise(90_000, 4), Some("2-3"), true)
                .put("c3.bin", &noise(70_000, 5), Some("3"), true)
                .add("d.bin", &noise(70_000, 6));
            case.chunk_info = Some(concat!(
                r#"<chunk_info chunk_count="5" scenario_count="2"><chunks supported_languages="en-US en-GB fr vi" default_language="en-US"><chunk id="0" label="Base"/>"#,
                r#"<chunk id="1" label="English" languages="en-US en-GB"/><chunk id="2" label="Fr" languages="fr"/><chunk id="3" label="Vi &amp; co" languages="vi"/></chunks>"#,
                r#"<scenarios default_id="1"><scenario id="0" type="sp" initial_chunk_count="1" label="Story">0 1 2 3</scenario>"#,
                r#"<scenario id="1" type="mp" initial_chunk_count="2" label="Multi">0 3 1-2</scenario></scenarios></chunk_info>"#
            ));
            check("base-chunks", case);
        });
    });
}

#[test]
fn dlc_and_updates_match_sonys_tool() {
    let t = tempfile::tempdir().expect("tạm");
    let dir = t.path();
    check("dlc-data", Case::new(dir, "dlc-data", Kind::AddContent, true).metadata("ac", "").add("dlc/a.txt", &text(200_000, 2)).add("dlc/b.bin", &noise(100_000, 3)));
    check("dlc-nodata", Case::new(dir, "dlc-nodata", Kind::AddContentNoData, true).metadata("ac", ""));
    check("update-base", update_base(&dir.join("1")));
    let base = update_base(&dir.join("2")).pack("update-base", PENDING_LIMIT);
    for (name, full) in [("update-fast", false), ("update-full", true)] {
        let mut changed = noise(900_000, 2);
        changed[500_000] ^= 1;
        let case = patch(dir, name, full, base.clone())
            .add("eboot.bin", &program(1, SDK505))
            .add("a.bin", &changed)
            .add("sub/moved_here.bin", &noise(400_000, 3))
            .add("t.txt", &text(1_500_000, 4))
            .add("twice.bin", &noise(400_000, 3))
            .add("new.bin", &noise(150_000, 41));
        check(name, case);
    }
    check("update-newer-sdk", patch(dir, "update-newer-sdk", true, base.clone()).add("eboot.bin", &program(2, SDK1150)).add("a.bin", &noise(900_000, 2)));
    check("update-nothing-shared", patch(dir, "update-nothing-shared", true, base).add("eboot.bin", &program(9, SDK505)).add("new.txt", &text(100_000, 40)));
    // SDK của update và của base khác nhau (gặp ở game thật: base 11.50, update 5.05).
    let newer = || game(dir, "base-sdk1150", false).add("eboot.bin", &program(1, SDK1150)).add("a.bin", &noise(200_000, 2));
    check("base-sdk1150", newer());
    let base = newer().pack("base-sdk1150", 1);
    check("update-older-sdk", patch(dir, "update-older-sdk", false, base).add("eboot.bin", &program(2, SDK505)).add("a.bin", &noise(200_000, 3)));
}

/// Gói lớn hơn chỗ chờ trong bộ nhớ đi đường khác (ghi theo cận trên rồi dời), kết quả phải y hệt.
#[test]
fn moved_packages_match_too() {
    let t = tempfile::tempdir().expect("tạm");
    for (name, case) in [("base-blocks", blocks(t.path())), ("base-over-4gib", huge(t.path()))] {
        let wrong = differences(name, &case.pack(name, 0));
        assert!(wrong.is_empty(), "{name}:\n{}", wrong.join("\n"));
    }
}

/// Ba quy tắc mà bộ gói mẫu không chạm tới, đo riêng trên orbis-pub-cmd 3.87 với gói có phần thân sát mốc 512 KiB.
#[test]
fn update_body_near_a_boundary_follows_sonys_tool() {
    let t = tempfile::tempdir().expect("tạm");
    let dir = t.path();
    // Thân của base dài hơn thân của bản update để hai vị trí PFS khác nhau.
    let notes = "sce_sys/changeinfo/changeinfo.xml";
    let base = game(dir, "update-base", true).add("eboot.bin", &program(1, SDK505)).add("a.bin", &noise(900_000, 2)).add(notes, &[b' '; 600_000]);
    let base = base.pack("update-base", PENDING_LIMIT);
    let build = |name: &str, full: bool, padding: usize| {
        let case = patch(&dir.join(format!("{name}-{padding}")), name, full, base.clone()).add("eboot.bin", &program(1, SDK505)).add("a.bin", &noise(900_000, 2));
        fs::read(case.add(notes, &vec![b' '; padding]).pack(name, PENDING_LIMIT)).expect("đọc gói")
    };
    let rows = |data: &[u8]| -> Vec<[u64; 3]> {
        let rows = data[be32_at(data, 0x18) as usize..].chunks(32).take(be32_at(data, 0x10) as usize);
        rows.map(|row| [0, 16, 20].map(|at| u64::from(be32_at(row, at)))).collect()
    };
    let end = |data: &[u8]| rows(data).iter().map(|[_, at, size]| (at + size).next_multiple_of(16)).max().expect("mục");

    let plain = build("update-fast", false, 16);
    let (pfs, outer) = (be64_at(&plain, 0x410), be64_at(&plain, 0x418) / BLOCK64);
    let room = pfs - end(&plain) - (0x400 + 8 * outer).next_multiple_of(16) - 64;
    let fits = build("update-fast", false, 16 + room as usize);
    assert_eq!((be64_at(&fits, 0x410), be64_at(&fits, 0x28)), (pfs, pfs - 0x2000));
    let over = build("update-fast", false, 32 + room as usize);
    assert_eq!((be64_at(&over, 0x410), be64_at(&over, 0x28)), (pfs + 0x80000, pfs - 0x2000));
    assert_eq!(seal::sha256(&over[0x2000..pfs as usize]), over[0x160..0x180]);

    let full = build("update-full", true, 16);
    let table = rows(&full).into_iter().find(|r| r[0] == 0x408).expect("bảng delta");
    let table = &full[table[1] as usize..];
    assert_eq!(u32_at(table, 0x10), 0x0100_0101);
    let base = fs::read(&base).expect("đọc base");
    assert_ne!(be64_at(&base, 0x410), be64_at(&full, 0x410));
    assert_eq!(u64_at(table, 0x48), be64_at(&base, 0x410));
}

#[test]
#[should_panic(expected = "không được chứa")]
fn programs_are_refused_in_add_on_content() {
    let t = tempfile::tempdir().expect("tạm");
    Case::new(t.path(), "dlc-data", Kind::AddContent, true).metadata("ac", "").add("a.prx", &program(1, SDK505)).pack("dlc-data", PENDING_LIMIT);
}
