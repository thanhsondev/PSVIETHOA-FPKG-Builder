//! Cả vòng đời một game giả: đóng → giải, so từng byte ở mỗi bước.
#![allow(clippy::unwrap_used, reason = "mã kiểm thử")]

use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
};

use studio_core::{
    Error, Result,
    fsutil::walk,
    job::{CancelToken, JobCtx},
    ps5::ampr::{self, Info, PackOptions, UnpackOptions},
};

const EMU: &str = "ampr_emu.index";
const RUNTIME: &str = "fakelib/libSceAmpr.sprx";

fn noise(len: usize, seed: u32) -> Vec<u8> {
    let mut x = seed | 1;
    std::iter::repeat_with(|| {
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        x.to_le_bytes()[1]
    })
    .take(len)
    .collect()
}

/// Nén được vừa phải, để có cả khối zstd lẫn khối thô.
fn mixed(len: usize, seed: u32) -> Vec<u8> {
    noise(len, seed).into_iter().enumerate().map(|(i, b)| if i / 1000 % 3 == 0 { b } else { b"abcdefgh"[i % 8] }).collect()
}

struct Lab {
    root: tempfile::TempDir,
    cancel: CancelToken,
}

impl Lab {
    fn new() -> Self {
        let lab = Self { root: tempfile::tempdir().unwrap(), cancel: CancelToken::new() };
        let files: [(&str, Vec<u8>); 11] = [
            ("eboot.bin", noise(5000, 1)),
            ("boot2.bin", [&[0x54, 0x14, 0xF5, 0xEE][..], &noise(900, 2)].concat()),
            ("sce_sys/param.json", r#"{"titleId":"PPSA00001","contentVersion":"01.000.000","localizedParameters":{"defaultLanguage":"vi-VN","vi-VN":{"titleName":"Thử"}}}"#.into()),
            ("data/lon.pak", mixed(9_000_001, 3)),
            ("data/lon2.pak", mixed(5_000_000, 4)),
            ("data/mot_byte", vec![7]),
            ("data/dung_1_khoi", mixed(1 << 18, 5)),
            ("data/ngau_nhien", noise(700_000, 6)),
            ("data/Tiếng Việt.txt", mixed(3000, 7)),
            ("data/rong.dat", vec![]),
            ("ampr_emu.log", b"bo di".to_vec()),
        ];
        for (name, data) in files {
            lab.write("game", name, &data);
        }
        fs::create_dir_all(lab.path("game/thu_muc_rong")).unwrap();
        lab
    }

    fn path(&self, rel: &str) -> PathBuf {
        self.root.path().join(rel)
    }

    fn write(&self, dir: &str, name: &str, data: &[u8]) {
        let path = self.path(dir).join(name);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, data).unwrap();
    }

    fn ctx(&self) -> JobCtx<'_> {
        JobCtx { cancel: &self.cancel, on_progress: &|_| (), on_log: &|_| () }
    }

    fn pack(&self, out: &str, threads: usize) -> Result<ampr::PackSummary> {
        let options = PackOptions { verify: true, threads, archive_id: Some([3; 16]), mtime: Some(1000), ..PackOptions::default() };
        ampr::pack(&self.path("game"), &self.path(out), &options, self.ctx())
    }

    fn unpack(&self, from: &str, out: &str) -> BTreeMap<String, Vec<u8>> {
        let options = UnpackOptions { mtime: Some(1000), ..UnpackOptions::default() };
        ampr::unpack(&Info::read(&self.path(from)).unwrap(), &self.path(out), &options, self.ctx()).unwrap();
        contents(&self.path(out))
    }
}

fn contents(dir: &Path) -> BTreeMap<String, Vec<u8>> {
    walk(dir).unwrap().files.into_iter().map(|f| (f.rel, fs::read(f.full).unwrap())).collect()
}

/// Nội dung game, bỏ những file Studio tự ghi.
fn game_files(mut all: BTreeMap<String, Vec<u8>>) -> BTreeMap<String, Vec<u8>> {
    all.retain(|name, _| ![EMU, RUNTIME, "ampr_emu.log"].contains(&name.as_str()));
    all
}

#[test]
fn packed_game_unpacks_to_the_original_bytes() {
    let lab = Lab::new();
    lab.pack("packed", 0).unwrap();
    let info = Info::read(&lab.path("packed")).unwrap();
    assert_eq!((info.problem.as_deref(), info.emu.issues.as_slice(), info.title.as_str()), (None, &[][..], "Thử"));
    let loose: Vec<_> = info.loose_files().map(|e| e.path.as_str()).collect();
    assert_eq!(loose, [EMU, "boot2.bin", "data/rong.dat", "eboot.bin", RUNTIME, "sce_sys/param.json"]);

    let got = lab.unpack("packed", "unpacked");
    assert_eq!(game_files(got), game_files(contents(&lab.path("game"))));
    assert!(lab.path("unpacked/thu_muc_rong").is_dir());
}

#[test]
fn output_does_not_depend_on_thread_count() {
    let lab = Lab::new();
    lab.pack("one", 1).unwrap();
    lab.pack("many", 16).unwrap();
    assert_eq!(contents(&lab.path("one")), contents(&lab.path("many")));
}

#[test]
fn selected_files_only_are_extracted() {
    let lab = Lab::new();
    lab.pack("packed", 0).unwrap();
    let only = |names: &[&str]| UnpackOptions { only: Some(names.iter().map(|n| (*n).to_owned()).collect()), ..UnpackOptions::default() };
    let info = Info::read(&lab.path("packed")).unwrap();
    ampr::unpack(&info, &lab.path("some"), &only(&["data/lon.pak", "eboot.bin"]), lab.ctx()).unwrap();
    assert_eq!(contents(&lab.path("some")).into_keys().collect::<Vec<_>>(), ["data/lon.pak", "eboot.bin"]);
    assert!(ampr::unpack(&info, &lab.path("none"), &only(&["khong/co"]), lab.ctx()).is_err());
}

#[test]
fn damaged_volume_is_reported_not_extracted() {
    let lab = Lab::new();
    lab.pack("packed", 0).unwrap();
    let volume = lab.path("packed/ampr_zstd-000.pak");
    let mut data = fs::read(&volume).unwrap();
    let last = data.len() - 1;
    data[1000] ^= 0xFF;
    data[last] ^= 0xFF;
    fs::write(&volume, data).unwrap();
    let info = Info::read(&lab.path("packed")).unwrap();
    assert!(matches!(ampr::unpack(&info, &lab.path("out"), &UnpackOptions::default(), lab.ctx()), Err(Error::Corrupt(_))));
}

#[test]
fn unsafe_requests_are_refused() {
    let lab = Lab::new();
    assert!(lab.pack("game/ben_trong", 0).is_err());
    lab.write("co_san", "x", b"1");
    assert!(lab.pack("co_san", 0).is_err());
    lab.cancel.cancel();
    assert!(lab.pack("huy", 0).unwrap_err().is_cancelled());
    assert!(!lab.path("huy/ampr_zstd.index").exists());
}
