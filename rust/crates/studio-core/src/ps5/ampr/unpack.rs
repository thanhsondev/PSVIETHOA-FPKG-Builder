//! Giải bản ZSTD ra thư mục mới: cả game, hoặc chỉ vài file.

use std::{
    collections::{BTreeSet, HashSet},
    fs::{self, File},
    io::Write as _,
    path::{Path, PathBuf},
    time::Duration,
};

use super::{
    CHUNK_SIZE, EMU_INDEX_NAME, FileRec, Index, Info, RUNTIME_PATH, chunk_count, emu_index, now_unix,
    rules::{is, is_runtime_log},
    runtime,
    volumes::{ChunkDecoder, Part, Volumes},
};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{copy_file, create_new, dir_has_entries, full_path, is_inside, require_space, safe_join, walk},
    job::{JobCtx, Meter},
    pipeline::{for_each, ordered, thread_count},
    text::group_digits,
};

/// File trên 16 khối (4 MiB): nhiều luồng cùng giải một file. Nhỏ hơn: mỗi luồng một file.
const BIG_CHUNKS: u64 = 16;
const FILE_THREADS: usize = 16;
const SPARE_SPACE: u64 = 64 << 20;

#[derive(Debug, Clone, Default)]
pub struct UnpackOptions {
    /// Giữ ampr-emu-ng thay vì trả lại `ampr_emu` gốc.
    pub keep_runtime: bool,
    pub threads: usize,
    /// Chỉ xả đúng các file này; `None` = cả game.
    pub only: Option<HashSet<String>>,
    pub mtime: Option<i64>,
}

#[derive(Debug, Clone)]
pub struct UnpackSummary {
    pub folder: PathBuf,
    pub files: usize,
    pub bytes: u64,
    pub elapsed: Duration,
}

pub fn unpack(info: &Info, out: &Path, options: &UnpackOptions, ctx: JobCtx<'_>) -> Result<UnpackSummary> {
    let index = info.usable_index()?;
    let out = full_path(out)?;
    let whole_game = options.only.is_none();
    if is_inside(&out, &info.folder) {
        return Err(Error::invalid("Thư mục xuất phải nằm ngoài thư mục game đã đóng ZSTD."));
    }
    if whole_game && dir_has_entries(&out)? {
        return Err(Error::invalid(format!("Thư mục xuất đã có dữ liệu: {}", out.display())));
    }
    let wanted = |path: &str| options.only.as_ref().is_none_or(|only| only.contains(path));
    let loose: Vec<_> = info.loose_files().filter(|e| wanted(&e.path) && (!whole_game || keep_when_unpacking(&e.path, options, ctx))).collect();
    let packed: Vec<&FileRec> = index.files.iter().filter(|f| wanted(&f.path)).collect();
    if let Some(only) = &options.only {
        let found: HashSet<&str> = loose.iter().map(|e| e.path.as_str()).chain(packed.iter().map(|f| f.path.as_str())).collect();
        if let Some(missing) = only.iter().find(|p| !found.contains(p.as_str())) {
            return Err(Error::invalid(format!("Trong game không có file {missing}")));
        }
    }

    let total = loose.iter().map(|e| e.size).sum::<u64>() + packed.iter().map(|f| f.size).sum::<u64>();
    fs::create_dir_all(&out).at(&out)?;
    require_space(&out, total + SPARE_SPACE)?;
    // Tạo sẵn thư mục một lượt, khỏi hỏi lại hệ thống ở từng file.
    let paths = loose.iter().map(|e| e.path.as_str()).chain(packed.iter().map(|f| f.path.as_str()));
    let dirs: BTreeSet<&str> = paths.filter_map(|p| p.rsplit_once('/').map(|(dir, _)| dir)).collect();
    for dir in dirs.into_iter().chain(info.empty_dirs.iter().filter(|_| whole_game).map(String::as_str)) {
        let dir = safe_join(&out, dir)?;
        fs::create_dir_all(&dir).at(&dir)?;
    }

    let threads = thread_count(options.threads);
    let meter = Meter::new(ctx, total);
    for_each(
        &loose,
        threads.min(FILE_THREADS),
        ctx.cancel,
        || Ok(vec![0; 1 << 20]),
        |buf, e| {
            let to = safe_join(&out, &e.path)?;
            if !whole_game && to.exists() {
                fs::remove_file(&to).at(&to)?;
            }
            copy_file(&safe_join(&info.folder, &e.path)?, &to, buf, ctx.cancel, |n| meter.add(n, || format!("Chép {}", e.path)))
        },
    )?;
    let volumes = Volumes::open(&info.folder, index)?;
    let job = Decode { out: &out, index, volumes: &volumes, overwrite: !whole_game, ctx, meter: &meter };
    let (big, small): (Vec<&FileRec>, Vec<&FileRec>) = packed.iter().partition(|f| chunk_count(f.size) > BIG_CHUNKS);
    job.big_files(&big, threads)?;
    job.small_files(&small, threads.min(FILE_THREADS))?;

    if whole_game {
        finish_game(&out, options, ctx)?;
    }
    meter.finish();
    Ok(UnpackSummary { folder: out, files: loose.len() + packed.len(), bytes: total, elapsed: meter.elapsed() })
}

fn keep_when_unpacking(path: &str, options: &UnpackOptions, ctx: JobCtx<'_>) -> bool {
    if is_runtime_log(path) {
        ctx.log(format!("Bỏ {path}"));
        return false;
    }
    !is(path, EMU_INDEX_NAME) && (options.keep_runtime || !is(path, RUNTIME_PATH))
}

struct Decode<'a> {
    out: &'a Path,
    index: &'a Index,
    volumes: &'a Volumes,
    overwrite: bool,
    ctx: JobCtx<'a>,
    meter: &'a Meter<'a>,
}

impl Decode<'_> {
    fn create(&self, rel: &str) -> Result<(File, PathBuf)> {
        let path = safe_join(self.out, rel)?;
        let file = if self.overwrite { File::create(&path).at(&path)? } else { create_new(&path)? };
        Ok((file, path))
    }

    /// Một dòng chảy liên tục qua mọi file lớn: hết file này các luồng làm ngay khối đầu của file kế.
    fn big_files(&self, files: &[&FileRec], threads: usize) -> Result<()> {
        let parts = Part::all(files.iter().map(|f| f.size));
        let mut current = None;
        ordered(
            parts.len(),
            threads,
            self.ctx.cancel,
            ChunkDecoder::new,
            || (vec![0; CHUNK_SIZE], 0),
            |decoder, i, (plain, len)| {
                *len = decoder.decode(self.volumes, self.index, files[parts[i].file], parts[i].k, plain)?;
                Ok(())
            },
            |i, (plain, len)| {
                let file = files[parts[i].file];
                if parts[i].k == 0 {
                    let (out, path) = self.create(&file.path)?;
                    out.set_len(file.size).at(&path)?;
                    current = Some((out, path));
                }
                let (out, path) = current.as_mut().ok_or(Error::Internal("chưa mở file xuất"))?;
                out.write_all(&plain[..*len]).at(path)?;
                self.meter.add(*len as u64, || format!("Giải {}", file.path));
                Ok(())
            },
        )
    }

    fn small_files(&self, files: &[&FileRec], threads: usize) -> Result<()> {
        for_each(
            files,
            threads,
            self.ctx.cancel,
            || Ok((ChunkDecoder::new()?, Vec::new())),
            |(decoder, plain), file| {
                plain.clear();
                // Nhiều nhất BIG_CHUNKS khối nên luôn vừa bộ nhớ.
                plain.resize(usize::try_from(file.size).map_err(|_| Error::Internal("file nhỏ mà quá lớn"))?, 0);
                for (k, piece) in (0..).zip(plain.chunks_mut(CHUNK_SIZE)) {
                    decoder.decode(self.volumes, self.index, file, k, piece)?;
                }
                let (mut out, path) = self.create(&file.path)?;
                out.write_all(plain).at(&path)?;
                self.meter.add(file.size, || format!("Giải {}", file.path));
                Ok(())
            },
        )
    }
}

fn finish_game(out: &Path, options: &UnpackOptions, ctx: JobCtx<'_>) -> Result<()> {
    if !options.keep_runtime {
        let path = safe_join(out, RUNTIME_PATH)?;
        crate::fsutil::create_parent(&path)?;
        fs::write(&path, runtime::RELEASE).at(&path)?;
        ctx.log(format!("Runtime {RUNTIME_PATH} → {} gốc.", runtime::RELEASE_NAME));
    }
    let tree = walk(out)?;
    let path = out.join(EMU_INDEX_NAME);
    let table = emu_index::build(tree.files.iter().map(|f| (f.rel.as_str(), f.size)), options.mtime.unwrap_or_else(now_unix))?;
    fs::write(&path, table).at(&path)?;
    ctx.log(format!("Ghi mới {EMU_INDEX_NAME} cho {} file.", group_digits(tree.files.len() as u64)));
    Ok(())
}
