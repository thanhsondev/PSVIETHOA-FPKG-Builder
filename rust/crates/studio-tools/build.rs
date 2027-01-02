//! Gói thư mục `dist/tools` thành một khối nén để nhúng vào exe. Không có thư mục này thì vẫn dựng được, exe sẽ tìm
//! `tools` nằm cạnh nó.

use std::{
    env, fs,
    io::{self, Write as _},
    path::{Path, PathBuf},
};

use sha2::{Digest as _, Sha256};
use zstd::zstd_safe::CParameter;

/// Mã nguồn đi kèm garlic, tài liệu và script: chương trình không dùng khi chạy.
const SKIPPED: [&str; 3] = ["ps4/garlic-src/", "sony-sdk/scripts/", "sony-sdk/build"];

fn main() -> io::Result<()> {
    let root = Path::new(&env::var("CARGO_MANIFEST_DIR").map_err(io::Error::other)?).join("../../dist/tools");
    let out = PathBuf::from(env::var("OUT_DIR").map_err(io::Error::other)?);
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed={}", root.display());

    let mut files = Vec::new();
    if root.is_dir() {
        collect(&root, "", &mut files)?;
    }
    files.sort();

    let mut hash = Sha256::new();
    let mut packed = zstd::Encoder::new(Vec::new(), 19)?;
    packed.set_parameter(CParameter::WindowLog(26))?;
    let mut list = String::new();
    for name in &files {
        let data = fs::read(root.join(name))?;
        hash.update(name.as_bytes());
        hash.update(&data);
        packed.write_all(&data)?;
        list += &format!("({name:?}, {}), ", data.len());
    }
    fs::write(out.join("tools.zst"), packed.finish()?)?;
    let id: String = hash.finalize().iter().take(6).map(|b| format!("{b:02x}")).collect();
    fs::write(out.join("list.rs"), format!("const ID: &str = {id:?};\nconst FILES: &[(&str, usize)] = &[{list}];\n"))
}

fn collect(dir: &Path, prefix: &str, files: &mut Vec<String>) -> io::Result<()> {
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let name = entry.file_name().into_string().map_err(|n| io::Error::other(format!("tên tệp lạ: {}", n.display())))?;
        let name = format!("{prefix}{name}");
        if entry.file_type()?.is_dir() {
            collect(&entry.path(), &format!("{name}/"), files)?;
        } else if !SKIPPED.iter().any(|s| name.starts_with(s)) {
            files.push(name);
        }
    }
    Ok(())
}
