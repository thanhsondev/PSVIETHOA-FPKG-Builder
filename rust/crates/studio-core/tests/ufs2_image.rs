//! download0.dat: đọc, kiểm và ghi trên những ổ UFS2 nhỏ dựng ngay trong bài kiểm thử.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

#[path = "support/disk.rs"]
mod disk;

use std::{
    fs,
    io::{Seek as _, SeekFrom, Write as _},
    path::{Path, PathBuf},
};

use disk::{BLOCK, CG_AT, DATA_AT, INODES, TABLE_AT, format};
use sha2::{Digest as _, Sha256};
use studio_core::{
    Error, Result,
    job::{CancelToken, JobCtx},
    ps5::ufs2::{
        Image, NodeKind, Report,
        edit::{self, Edit, Options, Outcome},
        is_ufs2,
    },
};

fn noise(len: usize) -> Vec<u8> {
    (0..u32::try_from(len).unwrap()).map(|i| (i.wrapping_mul(2_654_435_761) >> 24).to_le_bytes()[0]).collect()
}

struct Lab {
    dir: tempfile::TempDir,
    dat: PathBuf,
}

impl Lab {
    fn new(groups: usize, per_group: usize) -> Self {
        let dir = tempfile::tempdir().unwrap();
        let dat = dir.path().join("download0.dat");
        fs::write(&dat, format(groups, per_group)).unwrap();
        Self { dir, dat }
    }

    fn file(&self, name: &str, data: &[u8]) -> PathBuf {
        let path = self.dir.path().join("pc").join(name);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, data).unwrap();
        path
    }

    /// Ghi ra bản mới rồi thay bản cũ bằng nó.
    fn apply(&self, edits: &[Edit]) -> Result<Outcome> {
        self.apply_with(edits, Options::default())
    }

    fn apply_with(&self, edits: &[Edit], options: Options) -> Result<Outcome> {
        let before = fs::read(&self.dat).unwrap();
        let out = self.dir.path().join("mới.dat");
        let result = edit::write(&self.dat, &out, edits, options, JobCtx { cancel: &CancelToken::new(), on_progress: &|_| (), on_log: &|_| () });
        assert!(fs::read(&self.dat).unwrap() == before, "file nguồn không được đụng tới");
        assert!(!self.dir.path().join("mới.dat.partial").exists());
        assert_eq!(out.exists(), result.is_ok());
        if result.is_ok() {
            fs::rename(&out, &self.dat).unwrap();
        }
        result
    }

    fn image(&self) -> Image<fs::File> {
        Image::open(&self.dat).unwrap()
    }

    fn check(&self) -> Report {
        self.image().check(&CancelToken::new()).unwrap()
    }

    fn paths(&self) -> Vec<String> {
        let tree = self.image().tree().unwrap();
        let mut out = Vec::new();
        tree.visit(&mut |n| out.push(n.path.clone()));
        out
    }

    fn poke(&self, at: usize, bytes: &[u8]) -> Vec<u8> {
        let old = fs::read(&self.dat).unwrap()[at..at + bytes.len()].to_vec();
        let mut f = fs::OpenOptions::new().write(true).open(&self.dat).unwrap();
        f.seek(SeekFrom::Start(at as u64)).unwrap();
        f.write_all(bytes).unwrap();
        old
    }
}

fn put(path: &str, source: &Path) -> Edit {
    Edit::PutFile { path: path.to_owned(), source: source.to_owned() }
}

fn delete(path: &str) -> Edit {
    Edit::Delete { path: path.to_owned() }
}

fn sha(data: &[u8]) -> String {
    use std::fmt::Write as _;
    Sha256::digest(data).iter().fold(String::new(), |mut s, b| {
        write!(s, "{b:02x}").unwrap();
        s
    })
}

#[test]
fn an_empty_disk_is_read_and_consistent() {
    let lab = Lab::new(2, 200);
    let report = lab.check();
    assert!(report.is_ok(), "{report}");
    assert_eq!((report.inodes, report.directories, report.files), (1, 1, 0));
    let image = lab.image();
    assert_eq!(image.title_id().as_deref(), Some("PPSA12345"));
    assert_eq!(image.write_blocker(), None);
    assert!(is_ufs2(&lab.dat) && !is_ufs2(lab.dir.path()));
}

/// Cỡ file đi qua mọi mốc: rỗng, lẻ khối, đủ 12 khối trực tiếp, gián tiếp một tầng, hai tầng. Khối 4 KB: 512 con trỏ mỗi bảng.
#[test]
fn files_of_every_shape_round_trip_and_deleting_restores_the_disk() {
    let lab = Lab::new(4, 700);
    let sizes = [0, 1, BLOCK, 12 * BLOCK, 12 * BLOCK + 1, 524 * BLOCK, 524 * BLOCK + 1, 1100 * BLOCK + 77];
    for (i, size) in sizes.iter().enumerate() {
        lab.file(&format!("Mod/Sub{}/F{i}.PAK", i % 3), &noise(*size));
    }
    fs::create_dir_all(lab.dir.path().join("pc/Mod/Rỗng")).unwrap();
    let start = lab.image();
    let (blocks, inodes) = (start.free_blocks(), start.free_inodes());
    drop(start);
    let folder = Edit::PutFolder { path: "/mods/~Mods/Mod".to_owned(), source: lab.dir.path().join("pc/Mod") };
    let guess = edit::estimate(&mut lab.image(), std::slice::from_ref(&folder), Options::default()).unwrap();
    let done = lab.apply(&[folder]).unwrap();
    assert_eq!((done.added.len(), done.directories, done.deleted), (8, 7, 0));
    let mut image = lab.image();
    assert!(blocks - image.free_blocks() <= guess.need_blocks);
    for (i, size) in sizes.iter().enumerate() {
        let path = format!("/mods/~mods/mod/sub{}/f{i}.pak", i % 3);
        assert_eq!(image.sha256(&path).unwrap(), sha(&noise(*size)), "{path}");
    }
    assert_eq!(image.sha256("/MODS/~mods/Mod/sub1/F1.pak").unwrap(), sha(&noise(1)), "tra không phân biệt hoa thường");

    let out = lab.dir.path().join("ra");
    let ctx = JobCtx { cancel: &CancelToken::new(), on_progress: &|_| (), on_log: &|_| () };
    let got = image.extract("/mods/~mods/mod", &out, ctx).unwrap();
    assert_eq!((got.files, got.bytes), (8, sizes.iter().map(|s| *s as u64).sum()));
    assert!(fs::read(out.join("mod/sub1/f7.pak")).unwrap() == noise(sizes[7]));
    assert!(out.join("mod/rỗng").is_dir());
    drop(image);

    let done = lab.apply(&[delete("/mods")]).unwrap();
    assert_eq!(done.deleted, 8);
    let image = lab.image();
    assert_eq!((image.free_blocks(), image.free_inodes(), image.directories()), (blocks, inodes, 1));
    // Mặc định ghi 0 lên khối được trả: không còn dấu vết nội dung cũ.
    let disk = fs::read(&lab.dat).unwrap();
    let mark = &noise(BLOCK)[..32];
    assert!(!disk.windows(32).any(|w| w == mark));
}

#[test]
fn directories_grow_shrink_and_reuse_gaps() {
    let lab = Lab::new(2, 400);
    let empty = lab.file("x", b"");
    let name = |i: usize| format!("/many/{i:03}_{}", "n".repeat(i * 7 % 120));
    let edits: Vec<_> = (0..200).map(|i| put(&name(i), &empty)).collect();
    lab.apply(&edits).unwrap();
    assert_eq!(lab.image().tree().unwrap().file_count(), 200);
    let (odd, rest): (Vec<_>, Vec<_>) = (0..200).partition(|i| i % 2 == 1);
    lab.apply(&odd.iter().map(|i| delete(&name(*i))).collect::<Vec<_>>()).unwrap();
    lab.apply(&odd.iter().map(|i| put(&format!("/many/lại{i}"), &empty)).collect::<Vec<_>>()).unwrap();
    let paths = lab.paths();
    assert_eq!(paths.len(), 2 + 200);
    assert!(rest.iter().all(|i| paths.contains(&name(*i))));
}

#[test]
fn replacing_a_file_keeps_everything_else() {
    let lab = Lab::new(1, 400);
    let (a, b) = (lab.file("a", &noise(50_000)), lab.file("b", &noise(9000)));
    let plain = Options { lower_case: false, ..Options::default() };
    lab.apply_with(&[put("/mods/Game.PAK", &a), put("/mods/khác.pak", &a)], plain).unwrap();
    assert!(lab.check().notes.iter().any(|n| n.contains("chữ hoa")));
    let done = lab.apply(&[put("/MODS/game.pak", &b)]).unwrap();
    assert!(done.warnings.iter().any(|w| w.contains("Game.PAK")), "{:?}", done.warnings);
    assert_eq!(lab.paths(), ["/", "/mods", "/mods/game.pak", "/mods/khác.pak"]);
    assert_eq!(lab.image().sha256("/mods/game.pak").unwrap(), sha(&noise(9000)));
    assert_eq!(lab.image().sha256("/mods/khác.pak").unwrap(), sha(&noise(50_000)));
    assert!(done.free_after > done.free_before);
}

#[test]
fn impossible_edits_are_refused_before_anything_is_written() {
    let lab = Lab::new(1, 200);
    let small = lab.file("a", b"abc");
    lab.apply(&[put("/mods/a", &small)]).unwrap();
    let huge = lab.file("to", &noise(200 * BLOCK));
    for (edits, why) in [
        (vec![put("/to", &huge)], "Không đủ chỗ"),
        (vec![put("/mods", &small)], "đang là thư mục"),
        (vec![put("/mods/a/b", &small)], "là file, không phải thư mục"),
        (vec![delete("/")], "thư mục gốc"),
        (vec![put("/../x", &small)], "Tên không dùng được"),
        (vec![put(&format!("/{}", "d".repeat(256)), &small)], "Tên không dùng được"),
        (vec![put("/b", &lab.dir.path().join("không có"))], "không có"),
    ] {
        let e = lab.apply(&edits).unwrap_err().to_string();
        assert!(e.contains(why), "{e}");
    }
    assert!(lab.apply(&[delete("/không/có")]).unwrap().warnings[0].contains("Không có để xoá"));
    assert_eq!(lab.paths(), ["/", "/mods", "/mods/a"]);
}

#[test]
fn zeroing_free_space_wipes_leftovers() {
    let lab = Lab::new(1, 200);
    let a = lab.file("a", &noise(40_000));
    lab.apply(&[put("/a", &a)]).unwrap();
    lab.apply_with(&[delete("/a")], Options { zero_freed: false, ..Options::default() }).unwrap();
    let has_leftover = || fs::read(&lab.dat).unwrap().windows(32).any(|w| w == &noise(32)[..]);
    assert!(has_leftover());
    lab.apply_with(&[], Options { zero_all_free: true, ..Options::default() }).unwrap();
    assert!(!has_leftover());
}

/// Làm hỏng có chủ đích: bộ kiểm phải chỉ ra đúng chỗ.
#[test]
fn damage_is_found() {
    let lab = Lab::new(1, 200);
    let a = lab.file("a", &noise(20_000));
    lab.apply(&[put("/mods/a", &a)]).unwrap();
    let cg = CG_AT * BLOCK;
    let blocks_free = cg + 0xa8 + 17 * 4 + INODES / 8;
    let inode = |n: usize| TABLE_AT * BLOCK + n * 256;
    for (at, bytes, what) in [
        (blocks_free + 199 / 8, vec![0], "rò khối"),
        (blocks_free + (DATA_AT + 2) / 8, vec![0xff], "bitmap ghi trống"),
        (inode(2) + 2, vec![9], "nlink"),
        (inode(4) + 24, vec![1], "di_blocks"),
        (inode(4) + 112, vec![0xff, 0xff, 0xff], "ngoài ổ"),
        (inode(4) + 112, vec![1, 0], "metadata"),
        (cg + 0x18 + 8, vec![1], "cs_nifree"),
        (cg + 0xa8 + 4, vec![5], "cg_clustersum[1]"),
        (cg + 0x04, vec![0], "sai magic"),
        ((DATA_AT + 1) * BLOCK + 24 + 4, vec![3, 0], "reclen"),
    ] {
        let old = lab.poke(at, &bytes);
        let report = lab.check();
        assert!(report.errors.iter().any(|e| e.contains(what)), "{what}: {report}");
        lab.poke(at, &old);
    }
    assert!(lab.check().is_ok());
}

/// Dữ liệu rác không được làm chương trình chết hay ăn hết RAM.
#[test]
fn garbage_never_panics() {
    let lab = Lab::new(2, 120);
    let a = lab.file("a", &noise(60_000));
    lab.apply(&[put("/mods/a", &a), put("/b", &a)]).unwrap();
    let good = fs::read(&lab.dat).unwrap();
    let mut seed = 12345u32;
    let mut random = |n: usize| {
        seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
        (seed >> 8) as usize % n
    };
    let hot = [(65536, 0x560), (CG_AT * BLOCK, 0x200), (TABLE_AT * BLOCK + 512, 1024), ((DATA_AT + 1) * BLOCK, 512)];
    let mut opened = 0;
    for _ in 0..3000 {
        let mut bad = good.clone();
        for _ in 0..=random(3) {
            let (start, len) = hot[random(hot.len())];
            bad[start + random(len)] = [0, 0xff, 0x80, 1][random(4)];
        }
        let length = bad.len() as u64;
        let Ok(mut image) = Image::new(std::io::Cursor::new(bad), length, "rác") else { continue };
        opened += 1;
        let _ = image.tree();
        let _ = image.check(&CancelToken::new());
        let _ = image.sha256("/mods/a");
    }
    assert!(opened > 500, "{opened}");
}

#[test]
fn other_files_are_rejected() {
    let dir = tempfile::tempdir().unwrap();
    for (name, data) in [("nhỏ", noise(100)), ("rác", noise(200_000)), ("cụt", format(1, 200)[..150 * BLOCK].to_vec())] {
        let path = dir.path().join(name);
        fs::write(&path, data).unwrap();
        assert!(matches!(Image::open(&path), Err(Error::Corrupt(_))), "{name}");
    }
}

#[test]
fn names_that_differ_only_in_case_are_extracted_side_by_side() {
    let lab = Lab::new(1, 200);
    let (a, b) = (lab.file("a", b"mot"), lab.file("b", b"hai"));
    lab.apply_with(&[put("/d/AA.txt", &a), put("/d/ab.txt", &b)], Options { lower_case: false, ..Options::default() }).unwrap();
    // Đổi "ab.txt" thành "aa.txt" ngay trên ổ.
    let disk = fs::read(&lab.dat).unwrap();
    let at = disk.windows(6).position(|w| w == b"ab.txt").unwrap();
    lab.poke(at, b"aa.txt");
    let ctx = JobCtx { cancel: &CancelToken::new(), on_progress: &|_| (), on_log: &|_| () };
    lab.image().extract("/d", lab.dir.path(), ctx).unwrap();
    let mut found: Vec<_> = fs::read_dir(lab.dir.path().join("d")).unwrap().map(|e| fs::read(e.unwrap().path()).unwrap()).collect();
    found.sort();
    assert_eq!(found, [b"hai", b"mot"]);
    assert_eq!(lab.image().tree().unwrap().children[0].kind, NodeKind::Directory);
}
