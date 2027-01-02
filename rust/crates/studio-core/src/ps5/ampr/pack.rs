//! Đóng thư mục game thành bản ZSTD ở thư mục mới. Nguồn không bị sửa.

use std::{
    fs,
    path::{Path, PathBuf},
    time::Duration,
};

use sha2::{Digest as _, Sha256};

use super::{
    CHUNK_SIZE, DEFAULT_LEVEL, EMU_INDEX_NAME, FileRec, INDEX_NAME, Index, Info, MAX_VOLUMES, RUNTIME_PATH, RuntimeKind, VOLUME_HEADER, VOLUME_LIMIT, always_loose, bad, emu_index,
    frame,
    index::cmp_pack_order,
    is_pack_name, is_root_launcher, now_unix,
    rules::{is, is_lz4_index, is_runtime_log, valid_path},
    runtime,
    volumes::{ChunkDecoder, Part, Source, Sources, VolumeWriter, Volumes, write_headers},
};
use crate::{
    Error, Result,
    error::IoContext as _,
    fsutil::{FoundFile, Tree, copy_file, create_parent, dir_has_entries, full_path, is_inside, require_space, safe_join, walk},
    job::{JobCtx, Meter},
    pipeline::{for_each, ordered, thread_count},
    text::{format_size, group_digits},
};

const COPY_THREADS: usize = 8;
const COPY_BUFFER: usize = 1 << 20;
const SPARE_SPACE: u64 = 64 << 20;

#[derive(Debug, Clone)]
pub struct PackOptions {
    pub level: u8,
    /// 0 = theo máy.
    pub threads: usize,
    /// Giải lại toàn bộ và so SHA-256 từng khối với file gốc.
    pub verify: bool,
    /// Mã gói 16 byte; `None` = ngẫu nhiên. Đặt cố định để dựng lại y hệt từng byte.
    pub archive_id: Option<[u8; 16]>,
    /// Giờ ghi trong `ampr_emu.index`; `None` = bây giờ.
    pub mtime: Option<i64>,
}

impl Default for PackOptions {
    fn default() -> Self {
        Self { level: DEFAULT_LEVEL, threads: 0, verify: false, archive_id: None, mtime: None }
    }
}

#[derive(Debug, Clone)]
pub struct PackSummary {
    pub folder: PathBuf,
    pub packed_files: usize,
    pub loose_files: usize,
    pub volumes: usize,
    pub logical: u64,
    pub stored: u64,
    pub chunks: usize,
    pub zstd_chunks: usize,
    pub elapsed: Duration,
}

struct Layout {
    packed: Vec<Source>,
    loose: Vec<Source>,
    empty_dirs: Vec<String>,
}

pub fn pack(game: &Path, out: &Path, options: &PackOptions, ctx: JobCtx<'_>) -> Result<PackSummary> {
    let (game, out) = (full_path(game)?, full_path(out)?);
    check_request(&game, &out, options.level)?;
    let tree = walk(&game)?;
    check_source(&tree, ctx)?;
    log_runtime(&game, ctx)?;
    let layout = plan(tree, ctx);

    let runtime_size = runtime::NG.len() as u64;
    let rows = layout.packed.iter().chain(&layout.loose).map(|f| (f.name.as_str(), f.size)).chain([(RUNTIME_PATH, runtime_size)]);
    let emu = emu_index::build(rows, options.mtime.unwrap_or_else(now_unix))?;

    let packed_bytes: u64 = layout.packed.iter().map(|f| f.size).sum();
    let loose_bytes: u64 = layout.loose.iter().map(|f| f.size).sum();
    let threads = thread_count(options.threads);
    let loose_files = layout.loose.len() + 1; // thêm runtime
    ctx.log(format!(
        "Đóng ZSTD: {} file vào gói ({}), {} file để rời ({}) · mức {} · khối 256 KiB · {threads} luồng",
        group_digits(layout.packed.len() as u64),
        format_size(packed_bytes),
        group_digits(loose_files as u64),
        format_size(loose_bytes),
        options.level
    ));

    let most_volumes = packed_bytes.div_ceil(VOLUME_LIMIT - (VOLUME_HEADER + CHUNK_SIZE) as u64).max(1);
    if most_volumes > MAX_VOLUMES as u64 {
        return Err(Error::invalid("Game quá lớn cho gói ZSTD (tối đa 4.096 volume)."));
    }
    fs::create_dir_all(&out).at(&out)?;
    require_space(&out, loose_bytes + packed_bytes + most_volumes * VOLUME_HEADER as u64 + emu.len() as u64 + runtime_size + SPARE_SPACE)?;

    let meter = Meter::new(ctx, loose_bytes + packed_bytes * if options.verify { 2 } else { 1 });
    copy_loose(&out, &layout, ctx, &meter)?;
    let runtime_path = safe_join(&out, RUNTIME_PATH)?;
    create_parent(&runtime_path)?;
    fs::write(&runtime_path, runtime::NG).at(&runtime_path)?;
    let emu_path = out.join(EMU_INDEX_NAME);
    fs::write(&emu_path, emu).at(&emu_path)?;

    let parts = Part::all(layout.packed.iter().map(|f| f.size));
    let (index, digests) = write_volumes(&out, &layout.packed, &parts, options, threads, ctx, &meter)?;
    write_headers(&out, &index)?;
    // Index ghi cuối cùng: việc dở dang không bao giờ trông như gói hoàn chỉnh.
    let index_path = out.join(INDEX_NAME);
    fs::write(&index_path, index.encode()?).at(&index_path)?;

    let (stored, zstd_chunks) = (index.stored(), index.zstd_chunks());
    #[expect(clippy::cast_precision_loss, reason = "chỉ để hiện phần trăm")]
    let ratio = 100.0 * stored as f64 / packed_bytes.max(1) as f64;
    ctx.log(format!(
        "Đã ghi {} volume · {} khối ({} nén ZSTD) · {} → {} ({ratio:.1}%)",
        index.volume_sizes.len(),
        group_digits(parts.len() as u64),
        group_digits(zstd_chunks as u64),
        format_size(packed_bytes),
        format_size(stored)
    ));
    if options.verify {
        verify(&out, &parts, &digests, threads, ctx, &meter)?;
    }
    meter.finish();
    Ok(PackSummary {
        folder: out,
        packed_files: layout.packed.len(),
        loose_files,
        volumes: index.volume_sizes.len(),
        logical: packed_bytes,
        stored,
        chunks: parts.len(),
        zstd_chunks,
        elapsed: meter.elapsed(),
    })
}

fn check_request(game: &Path, out: &Path, level: u8) -> Result<()> {
    if !(1..=22).contains(&level) {
        return Err(Error::invalid("Mức nén ZSTD từ 1 đến 22."));
    }
    if !game.is_dir() {
        return Err(Error::invalid(format!("Không thấy thư mục {}", game.display())));
    }
    if is_inside(out, game) || is_inside(game, out) {
        return Err(Error::invalid("Thư mục xuất phải nằm ngoài thư mục game (và ngược lại)."));
    }
    if dir_has_entries(out)? {
        return Err(Error::invalid(format!("Thư mục xuất đã có dữ liệu: {}", out.display())));
    }
    Ok(())
}

fn check_source(tree: &Tree, ctx: JobCtx<'_>) -> Result<()> {
    let root_dirs = tree.empty_dirs.iter().map(String::as_str);
    if tree.files.iter().map(|f| f.rel.as_str()).chain(root_dirs).any(|p| is_pack_name(p.split('/').next().unwrap_or(p))) {
        return Err(Error::invalid("Game này đã đóng ZSTD (có ampr_zstd.index / ampr_zstd-*.pak) — giải ZSTD trước rồi mới đóng lại."));
    }
    if tree.files.iter().any(|f| is_lz4_index(&f.rel)) {
        return Err(Error::invalid("Game đang đóng gói LZ4 AMPR (ampr_assets.index) — hãy dùng bản game chưa đóng gói."));
    }
    if let Some(f) = tree.files.iter().find(|f| !valid_path(&f.rel) || f.rel.len() > usize::from(u16::MAX)) {
        return Err(Error::invalid(format!("Tên file không hợp lệ cho gói ZSTD: {}", f.rel)));
    }
    if !tree.files.iter().any(|f| is(&f.rel, "eboot.bin")) {
        ctx.log("! Không thấy eboot.bin ở gốc — chắc chắn đây là thư mục game PS5 (app0)?");
    }
    Ok(())
}

fn log_runtime(game: &Path, ctx: JobCtx<'_>) -> Result<()> {
    let (kind, note) = runtime::classify(game)?;
    ctx.log(match kind {
        RuntimeKind::None => format!("Cài runtime {} vào {RUNTIME_PATH}", runtime::NG_NAME),
        RuntimeKind::Ng => format!("Ghi lại runtime {} ({note})", runtime::NG_NAME),
        RuntimeKind::AmprEmu | RuntimeKind::Other => format!("Thay runtime {note} bằng {}", runtime::NG_NAME),
    });
    Ok(())
}

/// Chia file: vào gói (đã xếp theo thứ tự gói) hay để rời. Bỏ nhật ký, bảng cũ và runtime cũ.
fn plan(tree: Tree, ctx: JobCtx<'_>) -> Layout {
    let (mut packed, mut loose) = (Vec::new(), Vec::new());
    for FoundFile { rel, full, size } in tree.files {
        if is_runtime_log(&rel) {
            ctx.log(format!("Bỏ {rel}"));
            continue;
        }
        if is(&rel, EMU_INDEX_NAME) || is(&rel, RUNTIME_PATH) {
            continue;
        }
        let mut keep_loose = size == 0 || always_loose(&rel);
        if !keep_loose && is_root_launcher(&rel, &full) {
            ctx.log(format!("  {rel} để rời: file chạy ở gốc game, máy khởi động thẳng từ đĩa"));
            keep_loose = true;
        }
        let source = Source { name: rel, path: full, size };
        if keep_loose { loose.push(source) } else { packed.push(source) }
    }
    packed.sort_by(|a, b| cmp_pack_order(&a.name, &b.name));
    Layout { packed, loose, empty_dirs: tree.empty_dirs }
}

fn copy_loose(out: &Path, layout: &Layout, ctx: JobCtx<'_>, meter: &Meter<'_>) -> Result<()> {
    for_each(
        &layout.loose,
        COPY_THREADS,
        ctx.cancel,
        || Ok(vec![0; COPY_BUFFER]),
        |buf, f| {
            let to = safe_join(out, &f.name)?;
            create_parent(&to)?;
            copy_file(&f.path, &to, buf, ctx.cancel, |n| meter.add(n, || format!("Chép {}", f.name)))
        },
    )?;
    for dir in &layout.empty_dirs {
        let dir = safe_join(out, dir)?;
        fs::create_dir_all(&dir).at(&dir)?;
    }
    Ok(())
}

struct Slot {
    raw: Vec<u8>,
    compressed: Vec<u8>,
    raw_len: usize,
    /// `None` = để thô.
    compressed_len: Option<usize>,
    digest: [u8; 32],
}

/// Mỗi luồng tự đọc khối của mình rồi nén; luồng này ghi ra ổ theo đúng thứ tự.
fn write_volumes(out: &Path, files: &[Source], parts: &[Part], options: &PackOptions, threads: usize, ctx: JobCtx<'_>, meter: &Meter<'_>) -> Result<(Index, Vec<[u8; 32]>)> {
    let mut archive_id = [0; 16];
    match options.archive_id {
        Some(id) => archive_id = id,
        None => getrandom::fill(&mut archive_id).map_err(|_| Error::Internal("không lấy được số ngẫu nhiên"))?,
    }
    let sources = Sources::new(files);
    let mut writer = VolumeWriter::new(out, "", &[]);
    let mut chunks = Vec::with_capacity(parts.len());
    let mut digests = Vec::with_capacity(if options.verify { parts.len() } else { 0 });
    ordered(
        parts.len(),
        threads,
        ctx.cancel,
        || frame::compressor(options.level),
        || Slot { raw: vec![0; CHUNK_SIZE], compressed: vec![0; CHUNK_SIZE], raw_len: 0, compressed_len: None, digest: [0; 32] },
        |zstd, i, slot| {
            slot.raw_len = sources.read(parts[i], &mut slot.raw)?;
            let raw = &slot.raw[..slot.raw_len];
            slot.compressed_len = frame::compress(zstd, raw, &mut slot.compressed)?;
            if options.verify {
                slot.digest = Sha256::digest(raw).into();
            }
            Ok(())
        },
        |i, slot| {
            let chunk = match slot.compressed_len {
                Some(n) => writer.put(&slot.compressed[..n], true)?,
                None => writer.put(&slot.raw[..slot.raw_len], false)?,
            };
            chunks.push(chunk);
            if options.verify {
                digests.push(slot.digest);
            }
            meter.add_packed(slot.raw_len as u64, u64::from(chunk.stored));
            meter.add(slot.raw_len as u64, || format!("Nén {}", files[parts[i].file].name));
            Ok(())
        },
    )?;
    let volume_sizes = writer.finish()?;
    let index = Index { archive_id, level: options.level, files: records(files.iter().map(|f| (f.name.clone(), f.size)))?, chunks, volume_sizes };
    Ok((index, digests))
}

/// Bản ghi file với khối nằm liền nhau từ 0.
fn records(files: impl IntoIterator<Item = (String, u64)>) -> Result<Vec<FileRec>> {
    let mut next = 0u64;
    files
        .into_iter()
        .map(|(path, size)| {
            let first_chunk = u32::try_from(next).map_err(|_| bad("quá nhiều khối"))?;
            next += super::chunk_count(size);
            Ok(FileRec { path, size, first_chunk, store_only: false })
        })
        .collect()
}

/// Đọc lại gói như runtime, giải từng khối, so SHA-256 với dữ liệu gốc lúc đọc vào.
fn verify(out: &Path, parts: &[Part], digests: &[[u8; 32]], threads: usize, ctx: JobCtx<'_>, meter: &Meter<'_>) -> Result<()> {
    let info = Info::read(out)?;
    let index = info.usable_index()?;
    let volumes = Volumes::open(out, index)?;
    let jobs: Vec<(&Part, &[u8; 32])> = parts.iter().zip(digests).collect();
    for_each(
        &jobs,
        threads,
        ctx.cancel,
        || Ok((ChunkDecoder::new()?, vec![0; CHUNK_SIZE])),
        |(decoder, plain), (part, digest)| {
            let file = &index.files[part.file];
            let n = decoder.decode(&volumes, index, file, part.k, plain)?;
            if Sha256::digest(&plain[..n]).as_slice() != *digest {
                return Err(Error::corrupt(format!("Kiểm tra gói: SHA-256 sai ở {} (khối {})", file.path, part.k + 1)));
            }
            meter.add(n as u64, || format!("Kiểm {}", file.path));
            Ok(())
        },
    )?;
    ctx.log(format!("Kiểm tra: index, {} header volume và {} file giải ra khớp SHA-256 với file gốc.", index.volume_sizes.len(), group_digits(index.files.len() as u64)));
    Ok(())
}
