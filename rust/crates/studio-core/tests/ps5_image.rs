//! Nguồn dạng ảnh và dự án GP5: mọi ảnh ở đây do bài thử tự dựng.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

#[path = "support/disk.rs"]
mod disk;
#[path = "support/exfat.rs"]
mod exfat;
#[path = "support/pfs.rs"]
mod pfs;

use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::{Duration, SystemTime},
};

use exfat::{Builder, CLUSTER, How};
use pfs::Body;
use studio_core::{
    Error,
    fsutil::walk,
    job::{CancelToken, JobCtx},
    ps5::{
        fpkg::{self, BuildOptions, Kind as PkgKind, Toolkit},
        image::{Driver, Image, Kind, Mount, Opened, Project, Strategy, detect, driver},
        ufs2::edit::{self, Edit, Options},
    },
};

type Files = BTreeMap<String, Vec<u8>>;

fn noise(len: usize) -> Vec<u8> {
    (0..u32::try_from(len).unwrap()).map(|i| (i.wrapping_mul(2_654_435_761) >> 24).to_le_bytes()[0]).collect()
}

/// Mỗi tệp một nội dung, đủ kiểu cỡ: rỗng, lẻ cụm, tròn cụm, nhiều cụm.
fn game() -> Vec<(&'static str, Vec<u8>)> {
    vec![
        ("eboot.bin", noise(3 * CLUSTER + 17)),
        ("sce_sys/param.json", br#"{"contentId":"EP0001-PPSA00001_00-TESTGAME00000001"}"#.to_vec()),
        ("sce_sys/icon0.png", noise(5000)),
        ("sce_sys/trophy2/trophy00.ucp", noise(CLUSTER)),
        ("Data/Màn chơi/Tệp số 1 – tiếng Việt có tên rất dài.pak", noise(60 * CLUSTER + 1)),
        ("Data/zero.bin", Vec::new()),
        ("Data/one.bin", vec![7]),
    ]
}

struct Lab(tempfile::TempDir);

impl Lab {
    fn new() -> Self {
        Self(tempfile::tempdir().unwrap())
    }

    fn put(&self, name: &str, data: &[u8]) -> PathBuf {
        let path = self.0.path().join(name);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, data).unwrap();
        path
    }

    fn at(&self, name: &str) -> PathBuf {
        self.0.path().join(name)
    }
}

fn quiet<T>(work: impl FnOnce(JobCtx) -> T) -> T {
    work(JobCtx { cancel: &CancelToken::new(), on_progress: &|_| (), on_log: &|_| () })
}

fn open(path: &Path) -> studio_core::Result<Image> {
    Image::open(path, &CancelToken::new())
}

fn on_disk(root: &Path) -> Files {
    walk(root).unwrap().files.into_iter().map(|f| (f.rel, fs::read(f.full).unwrap())).collect()
}

fn in_memory(image: &Image) -> Files {
    let files = image.entries.iter().filter(|e| !e.is_dir());
    files.map(|e| (e.path.clone(), image.read_file(&e.path).unwrap().unwrap())).collect()
}

fn expected(files: &[(&str, Vec<u8>)]) -> Files {
    files.iter().map(|(p, d)| ((*p).to_owned(), d.clone())).collect()
}

/// Ảnh exFAT: game nằm trong `prefix`, kèm tệp rác, thư mục rỗng, một thư mục nhiều tệp tới mức dài hơn một cụm.
fn exfat_game(prefix: &str) -> (Vec<u8>, Files) {
    let mut b = Builder::new();
    let at = |p: &str| if prefix.is_empty() { p.to_owned() } else { format!("{prefix}/{p}") };
    let mut want = Files::new();
    for (i, (path, data)) in game().into_iter().enumerate() {
        b.file(&at(path), &data, if i % 2 == 0 { How::Scattered } else { How::Contiguous });
        want.insert(path.to_owned(), data);
    }
    let half = noise(3 * CLUSTER);
    b.file(&at("Data/half.bin"), &half, How::HalfWritten);
    let mut read = half.clone();
    read[half.len() / 2..].fill(0);
    want.insert("Data/half.bin".to_owned(), read);
    for i in 0..80 {
        let (path, data) = (format!("Data/many/file with a long name {i:03}.bin"), vec![i; usize::from(i) + 1]);
        b.file(&at(&path), &data, How::Contiguous);
        want.insert(path, data);
    }
    b.dir(&at("Data/Trống"));
    b.file(&at(".DS_Store"), b"rac", How::Contiguous).file(&at("Data/._x"), b"rac", How::Contiguous).file(&at("Data/__MACOSX/a"), b"rac", How::Contiguous);
    b.file("$RECYCLE.BIN/sce_sys/param.json", b"rac", How::Contiguous);
    (b.build(), want)
}

fn check_game(image: &Image, want: &Files, lab: &Lab) {
    assert!(in_memory(image) == *want);
    let out = lab.at("ra");
    quiet(|ctx| image.extract(&out, ctx)).unwrap();
    assert!(on_disk(&out) == *want);
    fs::remove_dir_all(out).unwrap();
}

#[test]
fn exfat_image_is_listed_read_and_extracted() {
    let lab = Lab::new();
    for (prefix, name) in [("", "a.exfat"), ("Đĩa/PPSA00001-app", "b.exfat")] {
        let (raw, want) = exfat_game(prefix);
        let path = lab.put(name, &raw);
        let image = open(&path).unwrap();
        assert_eq!((image.kind, image.root.as_str(), image.label.as_deref()), (Kind::ExFat, prefix, Some("GAME Việt")));
        let mut skipped = image.skipped.clone();
        skipped.sort();
        assert_eq!(skipped, if prefix.is_empty() { vec!["$RECYCLE.BIN", ".DS_Store", "Data/._x", "Data/__MACOSX"] } else { vec![".DS_Store", "Data/._x", "Data/__MACOSX"] });
        let stats = image.stats();
        assert_eq!((stats.files, stats.bytes), (want.len(), want.values().map(|d| d.len() as u64).sum()));
        assert_eq!(stats.largest, 60 * CLUSTER as u64 + 1);
        check_game(&image, &want, &lab);

        let out = lab.at("giờ");
        quiet(|ctx| image.extract(&out, ctx)).unwrap();
        assert!(out.join("Data/Trống").is_dir());
        // 2025-06-15 10:20:30 UTC+7
        let modified = fs::metadata(out.join("eboot.bin")).unwrap().modified().unwrap();
        assert_eq!(modified, SystemTime::UNIX_EPOCH + Duration::from_secs(1_749_957_630));
        let error = quiet(|ctx| image.extract(&out, ctx)).unwrap_err().to_string();
        assert!(error.contains("đã có tệp"), "{error}");
        assert!(out.join("eboot.bin").is_file(), "không được xoá thứ có sẵn");
        fs::remove_dir_all(out).unwrap();
    }
}

#[test]
fn partitioned_disks_are_found_by_content() {
    let lab = Lab::new();
    let (volume, want) = exfat_game("game");
    for gpt in [false, true] {
        let path = lab.put("dump.img", &exfat::partitioned(&volume, gpt));
        assert_eq!(detect(&path), Some(Kind::ExFat));
        check_game(&open(&path).unwrap(), &want, &lab);
    }
}

#[test]
fn source_kinds_are_told_apart() {
    let lab = Lab::new();
    assert_eq!(detect(lab.0.path()), Some(Kind::Folder));
    assert_eq!(detect(&lab.at("không có.exfat")), None);
    assert_eq!(detect(&lab.put("x.txt", b"abc")), None);
    for (name, kind) in [("a.EXFAT", Kind::ExFat), ("a.ffpfsc", Kind::Pfs), ("a.ffpfs", Kind::Pfs), ("a.ffpkg", Kind::Ufs), ("a.gp5", Kind::Gp5)] {
        assert_eq!(detect(&lab.put(name, b"")), Some(kind));
        assert!(Opened::open(&lab.at(name), &CancelToken::new()).is_err(), "{name} rỗng phải ra lỗi");
    }
    assert!(Opened::open(lab.0.path(), &CancelToken::new()).unwrap().is_none());
    assert!(Opened::open(&lab.at("x.txt"), &CancelToken::new()).is_err());
}

#[test]
fn image_without_a_game_folder_is_refused() {
    let lab = Lab::new();
    let mut b = Builder::new();
    b.file("a/b/c/d/sce_sys/param.json", b"{}", How::Contiguous).file("eboot.bin", b"x", How::Contiguous);
    let error = open(&lab.put("a.exfat", &b.build())).err().unwrap().to_string();
    assert!(error.contains("sce_sys") && error.contains("a.exfat"), "{error}");
}

fn ascii_game() -> Vec<(&'static str, Vec<u8>)> {
    vec![
        ("eboot.bin", noise(200_000)),
        ("sce_sys/param.json", b"{}".to_vec()),
        ("data/empty", Vec::new()),
        ("data/._x", b"rac".to_vec()),
        ("data/deep/er/a.pak", [noise(100_000), vec![0; 300_000]].concat()),
    ]
}

fn without_junk(mut files: Files) -> Files {
    files.remove("data/._x");
    files
}

#[test]
fn pfs_image_with_the_game_inside() {
    let lab = Lab::new();
    let want = without_junk(expected(&ascii_game()));
    for ppr in [false, true] {
        for packed in [false, true] {
            let files = ascii_game().into_iter().map(|(p, d)| (p, if packed && !d.is_empty() { pfs::pack(&d) } else { Body::Plain(d) })).collect();
            let raw = pfs::image(files, ppr);
            let path = lab.put("a.ffpfs", &raw);
            let image = open(&path).unwrap();
            assert_eq!((image.kind, image.inner.is_none(), image.skipped.len()), (Kind::Pfs, true, 1));
            check_game(&image, &want, &lab);

            // Chính ảnh đó nằm trong container nén.
            if !ppr {
                let path = lab.put("b.ffpfsc", &pfs::image(vec![("pfs_image.dat", pfs::pack(&raw))], false));
                let image = open(&path).unwrap();
                let inner = image.inner.as_ref().unwrap();
                assert_eq!((inner.name.as_str(), inner.kind, inner.size), ("pfs_image.dat", Kind::Pfs, raw.len() as u64));
                check_game(&image, &want, &lab);
            }
        }
    }
}

#[test]
fn container_with_an_exfat_image_inside() {
    let lab = Lab::new();
    let (raw, want) = exfat_game("PPSA00001-app");
    for (ppr, name, packed) in [(false, "PPSA00001.exfat", true), (true, "PPSA00001.exfat", true), (false, "không đuôi", true), (false, "a.exfat", false)] {
        let body = if packed { pfs::pack(&raw) } else { Body::Plain(raw.clone()) };
        let path = lab.put("a.ffpfsc", &pfs::image(vec![(name, body)], ppr));
        let image = open(&path).unwrap();
        let inner = image.inner.as_ref().unwrap();
        assert_eq!((image.kind, inner.kind, inner.name.as_str(), inner.size), (Kind::Pfs, Kind::ExFat, name, raw.len() as u64));
        assert_eq!(inner.stored < inner.size, packed);
        check_game(&image, &want, &lab);
    }
}

fn ufs_image(lab: &Lab, files: &[(&str, Vec<u8>)]) -> PathBuf {
    let (empty, out) = (lab.put("empty.dat", &disk::format(4, 700)), lab.at("game.ffpkg"));
    for (path, data) in files {
        lab.put(&format!("pc/{path}"), data);
    }
    fs::create_dir_all(lab.at("pc/rỗng")).unwrap();
    let edits = [Edit::PutFolder { path: "/".to_owned(), source: lab.at("pc") }];
    quiet(|ctx| edit::write(&empty, &out, &edits, Options { lower_case: false, ..Options::default() }, ctx)).unwrap();
    out
}

#[test]
fn ufs2_image_is_read_through_every_pointer_level() {
    let lab = Lab::new();
    let mut files = game();
    // Khối 4 KB: 12 khối trực tiếp, 512 khối gián tiếp một tầng, sau đó hai tầng.
    files.extend([("Data/l0", noise(12 * 4096)), ("Data/l1", noise(12 * 4096 + 1)), ("Data/l2", noise(700 * 4096 + 5)), ("Data/._r", b"rac".to_vec())]);
    let path = ufs_image(&lab, &files);
    let image = open(&path).unwrap();
    assert_eq!((image.kind, image.root.as_str(), image.skipped.as_slice()), (Kind::Ufs, "", &["Data/._r".to_owned()][..]));
    let mut want = expected(&files);
    want.remove("Data/._r");
    check_game(&image, &want, &lab);

    let raw = fs::read(&path).unwrap();
    let packed = lab.put("u.ffpfsc", &pfs::image(vec![("game.ffpkg", pfs::pack(&raw))], false));
    let image = open(&packed).unwrap();
    assert_eq!(image.inner.as_ref().unwrap().kind, Kind::Ufs);
    check_game(&image, &want, &lab);
}

/// Cắt cụt ở nhiều chỗ và đổi từng byte ở vùng bảng: chỉ được ra lỗi hoặc đọc được, không bao giờ panic hay treo.
#[test]
fn damaged_images_fail_cleanly() {
    let lab = Lab::new();
    let (exfat, _) = exfat_game("g");
    let ascii: Vec<_> = ascii_game().into_iter().map(|(p, d)| (p, if d.len() > 9 { pfs::pack(&d) } else { Body::Plain(d) })).collect();
    let pfs_plain = pfs::image(ascii, false);
    let container = pfs::image(vec![("a.exfat", pfs::pack(&exfat))], false);
    let ufs = fs::read(ufs_image(&lab, &ascii_game())).unwrap();
    // Các vùng bảng: đầu ổ, FAT, thư mục; superblock, inode, thư mục, bảng PFSC; superblock và inode UFS2.
    type Regions<'a> = &'a [(usize, usize)];
    let cases: [(&str, &[u8], Regions); 4] = [
        ("a.exfat", &exfat, &[(64, 112), (65536, 65536 + 600), (131_072, 131_072 + 400)]),
        ("a.ffpfs", &pfs_plain, &[(0, 0x100), (65536, 65536 + 168 * 9), (131_072, 131_072 + 300)]),
        ("a.ffpfsc", &container, &[(65536, 65536 + 168 * 3), (4 * 65536, 4 * 65536 + 0x430)]),
        ("a.ffpkg", &ufs, &[(65536, 65536 + 0x460), (disk::TABLE_AT * 4096, disk::TABLE_AT * 4096 + 256 * 9)]),
    ];
    let touch = |name: &str, raw: &[u8]| {
        let path = lab.put(name, raw);
        if let Ok(image) = open(&path) {
            for e in image.entries.iter().filter(|e| !e.is_dir() && e.size < 1 << 26) {
                let _ = image.read_file(&e.path);
            }
            true
        } else {
            false
        }
    };
    for (name, raw, regions) in cases {
        assert!(touch(name, raw));
        // Phần đuôi toàn số 0 là chỗ trống của ổ, cụt ở đó không mất gì.
        let used = raw.iter().rposition(|b| *b != 0).unwrap();
        for keep in [0, 511, 512, 65536, 66000, used / 3, used - 5000] {
            assert!(!touch(name, &raw[..keep]), "{name} cắt còn {keep}");
        }
        let mut refused = 0;
        for at in regions.iter().flat_map(|(a, b)| (*a..*b).step_by(23)) {
            for value in [0xFF, 0x80] {
                let mut bad = raw.to_vec();
                bad[at] ^= value;
                refused += usize::from(!touch(name, &bad));
            }
        }
        assert!(refused > 5, "{name}: {refused}");
    }
}

#[test]
fn failed_extraction_leaves_nothing_behind() {
    let lab = Lab::new();
    // Khối nén hỏng: mở được, tới lúc giải mới biết.
    let mut raw = pfs::image(
        vec![("sce_sys/param.json", Body::Plain(b"{}".to_vec())), ("big.bin", pfs::pack(&noise(1 << 20).into_iter().flat_map(|b| [b & 15; 3]).collect::<Vec<_>>()))],
        false,
    );
    let first = raw.windows(4).position(|w| w == b"PFSC").unwrap() + 65536;
    raw[first + 1000..first + 2000].fill(0xEE);
    let (image, out) = (open(&lab.put("a.ffpfs", &raw)).unwrap(), lab.at("ra"));
    let error = quiet(|ctx| image.extract(&out, ctx)).unwrap_err().to_string();
    assert!(error.contains("big.bin") && !out.exists(), "{error}");

    let (raw, _) = exfat_game("g");
    let image = open(&lab.put("b.exfat", &raw)).unwrap();
    let (cancel, out) = (CancelToken::new(), lab.at("huy"));
    fs::create_dir(&out).unwrap();
    let ctx = JobCtx { cancel: &cancel, on_progress: &|_| (), on_log: &|_| cancel.cancel() };
    assert!(image.extract(&out, ctx).unwrap_err().is_cancelled());
    assert!(fs::read_dir(&out).unwrap().next().is_none(), "thư mục có sẵn được giữ, nhưng phải trống");

    let temp = lab.at("tạm");
    let cancel = CancelToken::new();
    let opened = Opened::open(&lab.at("b.exfat"), &cancel).unwrap().unwrap();
    let ctx = JobCtx { cancel: &cancel, on_progress: &|_| (), on_log: &|_| cancel.cancel() };
    assert!(opened.prepare(Strategy::Extract, &temp, ctx).err().unwrap().is_cancelled());
    assert!(fs::read_dir(&temp).unwrap().next().is_none());
}

#[test]
fn names_windows_cannot_hold_are_refused_before_writing() {
    let lab = Lab::new();
    for bad in ["data/a:b", "data/con.txt", "data/A.bin"] {
        let files = vec![("sce_sys/param.json", Body::Plain(b"{}".to_vec())), ("data/a.bin", Body::Plain(b"1".to_vec())), (bad, Body::Plain(b"2".to_vec()))];
        let path = lab.put("a.ffpfs", &pfs::image(files, false));
        let out = lab.at("ra");
        let result = open(&path).and_then(|image| quiet(|ctx| image.extract(&out, ctx)));
        assert!(result.is_err() && !out.exists(), "{bad}");
    }
}

#[test]
fn opened_image_shows_its_facts_and_prepares_a_folder() {
    let lab = Lab::new();
    let (raw, want) = exfat_game("PPSA00001-app");
    let path = lab.put("a.ffpfsc", &pfs::image(vec![("PPSA00001.exfat", pfs::pack(&raw))], false));
    let opened = Opened::open(&path, &CancelToken::new()).unwrap().unwrap();
    assert!(opened.has_file("EBOOT.bin") && !opened.has_file("sce_sys") && opened.read_file("sce_sys/nope").unwrap().is_none());
    assert_eq!(opened.read_file("sce_sys/param.json").unwrap().as_ref(), want.get("sce_sys/param.json"));
    let facts: BTreeMap<_, _> = opened.facts().into_iter().collect();
    assert!(facts["Nguồn"].contains("exFAT") && facts["Thư mục game"] == "/PPSA00001-app" && facts["Bỏ qua"].starts_with('3'), "{facts:?}");
    let temp = lab.at("tạm");
    let prepared = quiet(|ctx| opened.prepare(Strategy::Extract, &temp, ctx)).unwrap();
    assert!(on_disk(prepared.folder()) == want);
    drop(prepared);
    assert!(fs::read_dir(&temp).unwrap().next().is_none(), "thư mục tạm tự xoá");
}

/// Máy không có Dokan đang chạy thì các bài gắn ổ không làm gì.
fn can_mount() -> bool {
    let state = driver();
    println!("{state}");
    matches!(state, Driver::Ready(_))
}

#[test]
fn mounted_images_read_like_folders_and_vanish_when_dropped() {
    if !can_mount() {
        return;
    }
    let lab = Lab::new();
    let cancel = CancelToken::new();
    let (raw, want) = exfat_game("PPSA00001-app");
    let first = Arc::new(open(&lab.put("Ảnh một.ffpfsc", &pfs::image(vec![("a.exfat", pfs::pack(&raw))], false))).unwrap());
    let second = Arc::new(open(&lab.put("hai.exfat", &raw)).unwrap());
    let point = lab.at("Chỗ gắn");
    fs::create_dir(&point).unwrap();
    assert!(Mount::new(second.clone(), Some(&lab.0.path().join("không có")), &cancel).is_err());
    assert!(Mount::new(second.clone(), Some(lab.0.path()), &cancel).is_err(), "thư mục đã có tệp");

    // Hai ổ cùng lúc: một ở chữ ổ, một trong thư mục.
    let (letter, folder) = (Mount::new(first, None, &cancel).unwrap(), Mount::new(second, Some(&point), &cancel).unwrap());
    assert_eq!((letter.folder().file_name().unwrap(), folder.folder()), ("game".as_ref(), point.join("hai").as_path()));
    std::thread::scope(|s| {
        for root in [letter.folder(), folder.folder()].repeat(3) {
            let want = &want;
            s.spawn(move || assert!(on_disk(root) == *want, "{}", root.display()));
        }
    });
    for root in [letter.folder(), folder.folder()] {
        assert!(root.join("DATA/TRỐNG").is_dir() && root.join("Sce_Sys/PARAM.json").is_file());
        for missing in ["nope", "nope/nope", "eboot.bin:x", ".DS_Store", "Data/__MACOSX"] {
            assert!(!root.join(missing).exists(), "{missing}");
        }
        let half = fs::read(root.join("Data/half.bin")).unwrap();
        assert!(half == want["Data/half.bin"]);
        assert_eq!(fs::metadata(root.join("eboot.bin")).unwrap().modified().unwrap(), SystemTime::UNIX_EPOCH + Duration::from_secs(1_749_957_630));
        // Chỉ đọc: không ghi, tạo, xoá hay đổi tên được gì.
        assert!(fs::write(root.join("eboot.bin"), b"x").is_err() && fs::write(root.join("mới"), b"x").is_err());
        assert!(fs::remove_file(root.join("eboot.bin")).is_err() && fs::create_dir(root.join("dir")).is_err());
        assert!(fs::rename(root.join("eboot.bin"), root.join("b")).is_err());
        assert!(on_disk(root) == want);
    }
    let gone = [letter.folder().to_owned(), folder.folder().to_owned()];
    drop((letter, folder));
    assert!(gone.iter().all(|g| !g.exists()));
    assert!(fs::read_dir(&point).unwrap().next().is_none(), "thư mục gắn trở lại như cũ");
}

#[test]
fn damaged_block_on_a_mounted_image_is_a_read_error() {
    if !can_mount() {
        return;
    }
    let lab = Lab::new();
    let mut raw = pfs::image(vec![("sce_sys/param.json", Body::Plain(b"{}".to_vec())), ("big.bin", pfs::pack(&[noise(200_000), vec![0; 90_000]].concat()))], false);
    let first = raw.windows(4).position(|w| w == b"PFSC").unwrap() + 65536;
    raw[first + 10..first + 200].fill(0xEE);
    let path = lab.put("a.ffpfs", &raw);
    let prepared = quiet(|ctx| Opened::open(&path, ctx.cancel).unwrap().unwrap().prepare(Strategy::Auto, &lab.at("tạm"), ctx)).unwrap();
    assert!(!prepared.folder().starts_with(lab.0.path()), "đọc thẳng từ ổ ảo: {}", prepared.folder().display());
    assert_eq!(fs::read(prepared.folder().join("sce_sys/param.json")).unwrap(), b"{}");
    assert!(fs::read(prepared.folder().join("big.bin")).is_err());
    let folder = prepared.folder().to_owned();
    drop(prepared);
    assert!(!folder.exists() && !lab.at("tạm").exists());
}

fn project(xml: &str) -> String {
    format!(
        r#"<?xml version="1.0" encoding="utf-8"?><psproject fmt="gp5" version="1000"><volume><volume_type>prospero_app</volume_type>
        <package passcode="00000000000000000000000000000001" content_id="EP0001-PPSA00001_00-TESTGAME00000001"/></volume>{xml}</psproject>"#
    )
}

fn paths(project: &Project) -> Vec<(String, String)> {
    let folder = project.path.parent().unwrap();
    project.files.iter().map(|f| (f.path.clone(), f.source.strip_prefix(folder).unwrap().to_string_lossy().replace('\\', "/"))).collect()
}

fn pairs(list: &[(&str, &str)]) -> Vec<(String, String)> {
    list.iter().map(|(a, b)| ((*a).to_owned(), (*b).to_owned())).collect()
}

#[test]
fn flat_project_takes_only_what_it_lists() {
    let lab = Lab::new();
    for (path, data) in [
        ("game/eboot.bin", "e"),
        ("game/sce_sys/param.json", "{}"),
        ("game/khác.bin", "k"),
        ("mod/font.ttf", "f"),
        ("mod/x.log", "l"),
        ("mod/sub/y.bin", "y"),
        ("theo-dich.bin", "t"),
    ] {
        lab.put(path, data.as_bytes());
    }
    let xml = project(
        r#"<files><file dst_path="eboot.bin" src_path="game\eboot.bin" chunk="0"/><file dst_path=".\sce_sys\param.json" src_path="game/sce_sys/param.json"/>
        <file dst_path="theo-dich.bin"/><file src_path="game/khác.bin"/><file dst_path="EBOOT.BIN" src_path="mod/font.ttf"/>
        <file dst_path="mất.bin" src_path="game/mất.bin"/><empty_dir dst_path="addcont0"/></files>
        <folders><dir dst_path="Mod" src_path="mod" file_exclude="*.log"><file dst_path="font.ttf" src_path="game/khác.bin"/><dir dst_path="ảo" virtual="true" src_path="game"/></dir>
        <dir dst_path="x" src_path="không có"/></folders>"#,
    );
    let gp5 = lab.put("dự án.gp5", xml.as_bytes());
    let p = Project::open(&gp5).unwrap();
    let want = [
        ("eboot.bin", "game/eboot.bin"),
        ("sce_sys/param.json", "game/sce_sys/param.json"),
        ("theo-dich.bin", "theo-dich.bin"),
        ("khác.bin", "game/khác.bin"),
        ("Mod/font.ttf", "game/khác.bin"),
        ("Mod/sub/y.bin", "mod/sub/y.bin"),
    ];
    assert_eq!(paths(&p), pairs(&want));
    assert_eq!((p.flat, p.root.as_deref(), p.missing.len(), p.is_dlc()), (true, Some(lab.at("game").as_path()), 2, false));
    assert_eq!((p.passcode.as_deref(), p.content_id.as_deref()), (Some("00000000000000000000000000000001"), Some("EP0001-PPSA00001_00-TESTGAME00000001")));
    let stats = p.stats();
    assert_eq!((stats.files, stats.dirs, stats.bytes), (6, 3, 7));

    let mut log = Vec::new();
    let lines = Mutex::new(&mut log);
    let ctx = JobCtx { cancel: &CancelToken::new(), on_progress: &|_| (), on_log: &|l| lines.lock().unwrap().push(l.to_owned()) };
    // Tệp chỉ đọc: xoá cây tạm vẫn phải được và không đụng tới tệp gốc.
    let locked = lab.at("game/eboot.bin");
    let mut attributes = fs::metadata(&locked).unwrap().permissions();
    attributes.set_readonly(true);
    fs::set_permissions(&locked, attributes).unwrap();
    let prepared = Opened::Project(p).prepare(Strategy::Auto, &lab.at("tạm"), ctx).unwrap();
    let root = prepared.folder().to_owned();
    let got: Vec<_> = on_disk(&root).into_iter().map(|(p, d)| (p, String::from_utf8(d).unwrap())).collect();
    let mut content = pairs(&[("eboot.bin", "e"), ("sce_sys/param.json", "{}"), ("theo-dich.bin", "t"), ("khác.bin", "k"), ("Mod/font.ttf", "k"), ("Mod/sub/y.bin", "y")]);
    content.sort();
    assert_eq!(got, content);
    assert!(root.join("addcont0").is_dir());
    drop(prepared);
    assert!(!root.exists() && fs::read(&locked).unwrap() == b"e");
    assert!(log.iter().any(|l| l.contains("mất.bin")), "{log:?}");
    let mut attributes = fs::metadata(&locked).unwrap().permissions();
    #[allow(clippy::permissions_set_readonly_false, reason = "Windows")]
    attributes.set_readonly(false);
    fs::set_permissions(&locked, attributes).unwrap();
}

#[test]
fn normal_project_takes_the_root_folder_minus_its_masks() {
    let lab = Lab::new();
    for path in ["g/eboot.bin", "g/sce_sys/param.json", "g/a.bak", "g/logs/x", "g/sub/logs/y", "g/sub/z.TMP", "g/sub/ok", "over/font"] {
        lab.put(path, path.as_bytes());
    }
    fs::create_dir_all(lab.at("g/rỗng")).unwrap();
    let body = r#"<global_exclude>*.bak;*.tmp</global_exclude><rootdir src_path="g" dir_exclude="LOGS"><file dst_path="sub/ok" src_path="over/font"/></rootdir>"#;
    // UTF-16, như vài công cụ .NET ghi ra.
    let wide: Vec<u8> = [0xFF, 0xFE].into_iter().chain(project(body).replace("utf-8", "utf-16").encode_utf16().flat_map(u16::to_le_bytes)).collect();
    let p = Project::open(&lab.put("p.gp5", &wide)).unwrap();
    assert_eq!(paths(&p), pairs(&[("sub/ok", "over/font"), ("eboot.bin", "g/eboot.bin"), ("sce_sys/param.json", "g/sce_sys/param.json")]));
    assert_eq!((p.flat, p.empty_dirs.as_slice(), p.missing.len()), (false, &["rỗng".to_owned()][..], 0));

    // Không ghi rootdir: lấy thư mục chứa dự án.
    let p = Project::open(&lab.put("g/q.gp5", project("").as_bytes())).unwrap();
    assert_eq!(p.root.as_deref(), Some(lab.at("g").as_path()));
    assert_eq!(p.files.len(), 8);
}

#[test]
fn broken_projects_are_refused() {
    let lab = Lab::new();
    for bad in ["", "abc", "<x/>", "<psproject>", "\u{0}\u{1}"] {
        assert!(matches!(Project::open(&lab.put("a.gp5", bad.as_bytes())), Err(Error::Corrupt(_))), "{bad:?}");
    }
    lab.put("a", b"1");
    let escape = project(r#"<files><file dst_path="../../x" src_path="a"/></files>"#);
    let opened = Opened::open(&lab.put("a.gp5", escape.as_bytes()), &CancelToken::new()).unwrap().unwrap();
    assert!(quiet(|ctx| opened.prepare(Strategy::Auto, &lab.at("tạm"), ctx)).is_err());
    assert!(!lab.at("x").exists());
}

/// So với thư mục đã đóng thành ảnh. `STUDIO_IMAGE` = ảnh thật, `STUDIO_IMAGE_SOURCE` = thư mục gốc của nó.
#[test]
#[ignore = "cần ảnh thật"]
fn real_image_matches_its_source_folder() {
    let (path, source) = (PathBuf::from(std::env::var_os("STUDIO_IMAGE").unwrap()), PathBuf::from(std::env::var_os("STUDIO_IMAGE_SOURCE").unwrap()));
    let started = std::time::Instant::now();
    let opened = Opened::open(&path, &CancelToken::new()).unwrap().unwrap();
    println!("mở {:?}: {:?} {:?}", started.elapsed(), opened.stats(), opened.facts());
    let lab = Lab::new();
    let started = std::time::Instant::now();
    let prepared = quiet(|ctx| opened.prepare(Strategy::Extract, &lab.at("tạm"), ctx)).unwrap();
    println!("giải {:?}", started.elapsed());
    let (got, mut want) = (on_disk(prepared.folder()), on_disk(&source));
    // Tệp thêm vào thư mục sau khi dựng ảnh thì ảnh không thể có.
    let modified = |p: &Path| fs::metadata(p).unwrap().modified().unwrap();
    let made = modified(&path);
    want.retain(|name, _| {
        let newer = modified(&source.join(name)) > made;
        if newer {
            println!("bỏ qua {name}: mới hơn ảnh");
        }
        !newer
    });
    let names = |f: &Files| f.keys().cloned().collect::<Vec<_>>();
    assert_eq!(names(&got), names(&want));
    for (path, data) in &want {
        assert!(got[path] == *data, "{path}");
    }
    println!("{} tệp giống từng byte", want.len());
    if can_mount() {
        let started = std::time::Instant::now();
        let opened = Opened::open(&path, &CancelToken::new()).unwrap().unwrap();
        let prepared = quiet(|ctx| opened.prepare(Strategy::Mount, &lab.at("tạm"), ctx)).unwrap();
        println!("gắn {:?} vào {}", started.elapsed(), prepared.folder().display());
        assert!(on_disk(prepared.folder()) == want);
        println!("đọc hết qua ổ ảo {:?}", started.elapsed());
        drop(prepared);
        println!("gỡ xong {:?}", started.elapsed());
    }
}

/// Đóng cùng một ảnh hai lần, qua ổ ảo và qua thư mục giải ra: hai gói phải dài bằng nhau (vài nghìn byte giờ đóng gói thì khác).
#[test]
#[ignore = "cần ảnh thật và bộ SDK"]
fn real_image_packs_the_same_through_the_mount() {
    let path = PathBuf::from(std::env::var_os("STUDIO_IMAGE").unwrap());
    let kit = Toolkit::open(Path::new(&std::env::var_os("STUDIO_KIT").unwrap())).unwrap();
    let lab = Lab::new();
    let build = |strategy: Strategy, name: &str| {
        let started = std::time::Instant::now();
        let opened = Opened::open(&path, &CancelToken::new()).unwrap().unwrap();
        let log = |line: &str| println!("{name}: {line}");
        let ctx = JobCtx { cancel: &CancelToken::new(), on_progress: &|_| (), on_log: &log };
        let prepared = opened.prepare(strategy, &lab.at("tam"), ctx).unwrap();
        let mut options = BuildOptions::new(PkgKind::Game, prepared.folder().to_owned(), lab.at(name));
        options.temp = Some(lab.at("tam"));
        let built = fpkg::build(&kit, &options, ctx).unwrap();
        println!("{name}: {} byte, {:?}", built.size, started.elapsed());
        built.package
    };
    let (mounted, extracted) = (build(Strategy::Mount, "gan"), build(Strategy::Extract, "giai"));
    let (a, b) = (fs::read(mounted).unwrap(), fs::read(extracted).unwrap());
    let differ = a.iter().zip(&b).filter(|(a, b)| a != b).count();
    println!("khác nhau {differ} byte");
    assert_eq!(a.len(), b.len());
}
