//! Kéo tệp từ khung PS5 ra Explorer hoặc Desktop kiểu "tệp ảo" của Windows: lúc thả, Explorer hỏi danh sách tệp rồi tự đọc
//! từng tệp qua một `IStream` nối thẳng với PS5, có hộp tiến độ của Explorer, không qua thư mục tạm.
//!
//! Dữ liệu kéo nằm ở luồng MTA và không cho COM coi là dùng chung được, nên mọi lần Explorer hỏi hay đọc đều chạy ở luồng
//! của COM: chép tệp 70 GB hay PS5 trả lời chậm thì cửa sổ vẫn mượt.
#![expect(unsafe_code, reason = "kéo thả của Windows chỉ có giao diện COM")]

use std::{
    cell::RefCell,
    collections::HashMap,
    ffi::c_void,
    mem::ManuallyDrop,
    ptr,
    sync::{
        Arc, Mutex, MutexGuard, Once, PoisonError,
        atomic::{AtomicBool, AtomicU64, Ordering},
        mpsc::channel,
    },
    thread,
};

use eframe::egui::Context;
use studio_core::{
    job::CancelToken,
    net::{
        ftp::{Client, Limits, Server},
        pull::{Node, Pull, tree},
    },
    text::{format_size, group_digits},
};
use windows::{
    Win32::{
        Foundation::{
            DATA_S_SAMEFORMATETC, DRAGDROP_S_CANCEL, DRAGDROP_S_DROP, DRAGDROP_S_USEDEFAULTCURSORS, DV_E_FORMATETC, E_NOTIMPL, E_OUTOFMEMORY, FILETIME, GlobalFree, HGLOBAL, HWND,
            LPARAM, OLE_E_ADVISENOTSUPPORTED, POINT, S_FALSE, S_OK, STG_E_INVALIDFUNCTION, STG_E_READFAULT, WPARAM,
        },
        Graphics::Gdi::ScreenToClient,
        Storage::FileSystem::{FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_NORMAL},
        System::{
            Com::{
                COINIT_MULTITHREADED, CoIncrementMTAUsage, CoInitializeEx, DATADIR_GET, DVASPECT_CONTENT, FORMATETC, IAdviseSink, IBindCtx, IDataObject, IDataObject_Impl,
                IEnumFORMATETC, IEnumSTATDATA, ISequentialStream_Impl, IStream, IStream_Impl, LOCKTYPE, Marshal::CoMarshalInterThreadInterfaceInStream, STATFLAG, STATFLAG_NONAME,
                STATSTG, STGC, STGMEDIUM, STGMEDIUM_0, STREAM_SEEK, STREAM_SEEK_CUR, STREAM_SEEK_END, STREAM_SEEK_SET, StructuredStorage::CoGetInterfaceAndReleaseStream,
                TYMED_HGLOBAL, TYMED_ISTREAM,
            },
            DataExchange::RegisterClipboardFormatW,
            Memory::{GMEM_MOVEABLE, GMEM_ZEROINIT, GlobalAlloc, GlobalLock, GlobalSize, GlobalUnlock},
            Ole::{DROPEFFECT, DROPEFFECT_COPY, DROPEFFECT_NONE, DoDragDrop, IDropSource, IDropSource_Impl, IDropTarget, RegisterDragDrop, ReleaseStgMedium, RevokeDragDrop},
            SystemServices::{MK_LBUTTON, MODIFIERKEYS_FLAGS},
        },
        UI::{
            Input::KeyboardAndMouse::GetCapture,
            Shell::{
                CFSTR_FILECONTENTS, CFSTR_FILEDESCRIPTORW, CFSTR_PREFERREDDROPEFFECT, FD_ATTRIBUTES, FD_FILESIZE, FD_PROGRESSUI, FD_UNICODE, FD_WRITESTIME, FILEDESCRIPTORW,
                IDataObjectAsyncCapability, IDataObjectAsyncCapability_Impl, SHCreateStdEnumFmtEtc, SHStrDupW,
            },
            WindowsAndMessaging::{GetCursorPos, GetPropW, KillTimer, PostMessageW, SetTimer, WM_LBUTTONUP, WindowFromPoint},
        },
    },
    core::{BOOL, Error, HRESULT, HSTRING, IUnknown, Interface as _, PCWSTR, Ref, Result, implement, w},
};

/// `cFileName` chỉ chứa được chừng này chữ, gồm cả chữ số 0 ở cuối.
const MAX_NAME: usize = 260;
const STGTY_STREAM: u32 = 2;

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

/// Lời báo cho người dùng sau khi Explorer làm xong: câu nói, và có phải lỗi không.
#[derive(Clone, Default)]
pub struct Report(Arc<Mutex<Vec<(String, bool)>>>);

impl Report {
    fn say(&self, ctx: &Context, text: String, bad: bool) {
        lock(&self.0).push((text, bad));
        ctx.request_repaint();
    }

    pub fn take(&self) -> Vec<(String, bool)> {
        std::mem::take(&mut *lock(&self.0))
    }
}

/// Những gì đang được kéo.
#[derive(Clone)]
pub struct Cargo {
    pub server: Server,
    pub limits: Limits,
    /// Đường dẫn trên PS5.
    pub paths: Vec<String>,
    pub report: Report,
    pub ctx: Context,
}

#[derive(Default)]
struct Count {
    files: AtomicU64,
    bytes: AtomicU64,
    /// Explorer đã nhận chép ở luồng riêng của nó.
    started: AtomicBool,
    running: AtomicBool,
    asynchronous: AtomicBool,
}

// ── bộ nhớ và định dạng ──

fn format_id(name: PCWSTR) -> u16 {
    // SAFETY: `name` là chuỗi hằng kết thúc bằng 0. Mã định dạng đăng ký luôn nằm trong 0xC000..=0xFFFF.
    let id = unsafe { RegisterClipboardFormatW(name) };
    u16::try_from(id).unwrap_or(0)
}

struct Formats {
    names: u16,
    contents: u16,
    effect: u16,
}

impl Formats {
    fn new() -> Self {
        Self { names: format_id(CFSTR_FILEDESCRIPTORW), contents: format_id(CFSTR_FILECONTENTS), effect: format_id(CFSTR_PREFERREDDROPEFFECT) }
    }
}

fn to_global(bytes: &[u8]) -> Result<HGLOBAL> {
    // SAFETY: khối vừa cấp có ít nhất `bytes.len()` byte và chỉ hàm này đang giữ nó; khoá trước khi ghi, mở khoá sau đó.
    unsafe {
        let handle = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, bytes.len().max(1))?;
        let to = GlobalLock(handle);
        if to.is_null() {
            let _ = GlobalFree(Some(handle));
            return Err(E_OUTOFMEMORY.into());
        }
        ptr::copy_nonoverlapping(bytes.as_ptr(), to.cast(), bytes.len());
        let _ = GlobalUnlock(handle);
        Ok(handle)
    }
}

fn from_global(handle: HGLOBAL) -> Vec<u8> {
    // SAFETY: `handle` do bên gọi COM trao, còn sống suốt lời gọi; chỉ đọc đúng cỡ mà Windows báo, và chỉ khi khoá được.
    unsafe {
        let from = GlobalLock(handle);
        if from.is_null() {
            return Vec::new();
        }
        let bytes = std::slice::from_raw_parts(from.cast::<u8>(), GlobalSize(handle)).to_vec();
        let _ = GlobalUnlock(handle);
        bytes
    }
}

fn global_medium(bytes: &[u8]) -> Result<STGMEDIUM> {
    Ok(STGMEDIUM { tymed: TYMED_HGLOBAL.0.cast_unsigned(), u: STGMEDIUM_0 { hGlobal: to_global(bytes)? }, pUnkForRelease: ManuallyDrop::new(None) })
}

fn file_time(t: Option<jiff::Timestamp>) -> Option<FILETIME> {
    /// Số nhịp 100 ns từ 1601 tới 1970.
    const EPOCH: i128 = 116_444_736_000_000_000;
    let ticks = u64::try_from(t?.as_nanosecond() / 100 + EPOCH).ok()?;
    let [low, high] = [ticks & 0xFFFF_FFFF, ticks >> 32].map(|n| u32::try_from(n).unwrap_or(0));
    Some(FILETIME { dwLowDateTime: low, dwHighDateTime: high })
}

/// Bảng `FILEGROUPDESCRIPTORW`: số mục, rồi mỗi mục một `FILEDESCRIPTORW`.
fn descriptor(nodes: &[Node]) -> std::result::Result<Vec<u8>, String> {
    let mut out = u32::try_from(nodes.len()).map_err(|_| "Quá nhiều tệp".to_owned())?.to_le_bytes().to_vec();
    out.reserve(nodes.len() * size_of::<FILEDESCRIPTORW>());
    for node in nodes {
        let mut file = FILEDESCRIPTORW { dwFileAttributes: if node.is_dir { FILE_ATTRIBUTE_DIRECTORY.0 } else { FILE_ATTRIBUTE_NORMAL.0 }, ..Default::default() };
        let mut flags = FD_ATTRIBUTES.0 | FD_PROGRESSUI.0 | FD_UNICODE.0;
        if !node.is_dir {
            flags |= FD_FILESIZE.0;
            [file.nFileSizeLow, file.nFileSizeHigh] = [node.size & 0xFFFF_FFFF, node.size >> 32].map(|n| u32::try_from(n).unwrap_or(0));
        }
        if let Some(time) = file_time(node.modified) {
            flags |= FD_WRITESTIME.0;
            file.ftLastWriteTime = time;
        }
        file.dwFlags = flags.cast_unsigned();
        let name: Vec<u16> = node.name.encode_utf16().collect();
        // Cắt tên thì tệp nọ đè tệp kia: thà không chép.
        if name.len() >= MAX_NAME {
            return Err(format!("Đường dẫn quá dài để kéo ra Explorer: {}. Dùng nút Tải về.", node.name));
        }
        let mut room = [0; MAX_NAME];
        room[..name.len()].copy_from_slice(&name);
        file.cFileName = room;
        // SAFETY: `FILEDESCRIPTORW` là cấu trúc C xếp sát (packed), không có byte đệm, nên đọc được trọn vẹn như dãy byte.
        out.extend_from_slice(unsafe { std::slice::from_raw_parts((&raw const file).cast::<u8>(), size_of::<FILEDESCRIPTORW>()) });
    }
    Ok(out)
}

// ── một tệp ──

/// Tệp trên PS5 dưới dạng luồng chỉ đọc.
#[implement(IStream, Agile = false)]
struct FileStream {
    pull: Mutex<Pull>,
    node: Node,
    cargo: Cargo,
    tally: Arc<Count>,
    ended: AtomicBool,
}

impl ISequentialStream_Impl for FileStream_Impl {
    fn Read(&self, pv: *mut c_void, cb: u32, pcbread: *mut u32) -> HRESULT {
        // SAFETY: theo quy ước của `ISequentialStream::Read`, `pv` trỏ tới ít nhất `cb` byte ghi được suốt lời gọi. Bên gọi có
        // thể đưa vùng nhớ chưa khởi tạo nên xoá trắng trước khi mượn làm `&mut [u8]`.
        let buf = unsafe {
            ptr::write_bytes(pv.cast::<u8>(), 0, cb as usize);
            std::slice::from_raw_parts_mut(pv.cast::<u8>(), cb as usize)
        };
        let mut pull = lock(&self.pull);
        let (read, code) = match pull.read(buf) {
            Ok(n) => (n, if n == buf.len() { S_OK } else { S_FALSE }),
            Err(e) => {
                self.cargo.report.say(&self.cargo.ctx, format!("{}: {e}", self.node.remote), true);
                (0, STG_E_READFAULT)
            }
        };
        if pull.position() == self.node.size && !self.ended.swap(true, Ordering::Relaxed) {
            self.tally.files.fetch_add(1, Ordering::Relaxed);
        }
        self.tally.bytes.fetch_add(read as u64, Ordering::Relaxed);
        if !pcbread.is_null() {
            // SAFETY: khác NULL thì là chỗ ghi số byte đã đọc, do bên gọi trao.
            unsafe { *pcbread = u32::try_from(read).unwrap_or(0) };
        }
        code
    }

    fn Write(&self, _: *const c_void, _: u32, _: *mut u32) -> HRESULT {
        STG_E_INVALIDFUNCTION
    }
}

impl IStream_Impl for FileStream_Impl {
    fn Seek(&self, dlibmove: i64, dworigin: STREAM_SEEK, plibnewposition: *mut u64) -> Result<()> {
        let mut pull = lock(&self.pull);
        let base = match dworigin {
            STREAM_SEEK_SET => 0,
            STREAM_SEEK_CUR => pull.position(),
            STREAM_SEEK_END => self.node.size,
            _ => return Err(STG_E_INVALIDFUNCTION.into()),
        };
        let target = base.checked_add_signed(dlibmove).filter(|t| *t <= self.node.size).ok_or(STG_E_INVALIDFUNCTION)?;
        pull.seek(target);
        if !plibnewposition.is_null() {
            // SAFETY: khác NULL thì là chỗ ghi vị trí mới, do bên gọi trao.
            unsafe { *plibnewposition = target };
        }
        Ok(())
    }

    fn SetSize(&self, _: u64) -> Result<()> {
        Err(STG_E_INVALIDFUNCTION.into())
    }

    fn CopyTo(&self, _: Ref<IStream>, _: u64, _: *mut u64, _: *mut u64) -> Result<()> {
        Err(E_NOTIMPL.into())
    }

    fn Commit(&self, _: &STGC) -> Result<()> {
        Ok(())
    }

    fn Revert(&self) -> Result<()> {
        Err(E_NOTIMPL.into())
    }

    fn LockRegion(&self, _: u64, _: u64, _: &LOCKTYPE) -> Result<()> {
        Err(E_NOTIMPL.into())
    }

    fn UnlockRegion(&self, _: u64, _: u64, _: u32) -> Result<()> {
        Err(E_NOTIMPL.into())
    }

    fn Stat(&self, pstatstg: *mut STATSTG, grfstatflag: &STATFLAG) -> Result<()> {
        let mut stat = STATSTG { r#type: STGTY_STREAM, cbSize: self.node.size, mtime: file_time(self.node.modified).unwrap_or_default(), ..Default::default() };
        if grfstatflag.0 & STATFLAG_NONAME.0 == 0 {
            let name = self.node.name.rsplit('\\').next().unwrap_or_default();
            // SAFETY: chuỗi nguồn sống suốt lời gọi; bản chép cấp bằng CoTaskMemAlloc, đúng thứ bên gọi sẽ giải phóng.
            stat.pwcsName = unsafe { SHStrDupW(&HSTRING::from(name))? };
        }
        // SAFETY: `pstatstg` là chỗ ghi kết quả do bên gọi trao.
        unsafe { pstatstg.write(stat) };
        Ok(())
    }

    fn Clone(&self) -> Result<IStream> {
        Err(E_NOTIMPL.into())
    }
}

// ── cả lần kéo ──

#[implement(IDataObject, IDataObjectAsyncCapability, Agile = false)]
struct Files {
    cargo: Cargo,
    formats: Formats,
    /// Cây tệp, chỉ hỏi PS5 khi nơi nhận cần tới (lúc thả).
    nodes: Mutex<Option<Arc<Vec<Node>>>>,
    /// Những gì nơi nhận gửi lại cho ta giữ hộ, ví dụ kết quả thả.
    kept: Mutex<HashMap<u16, Vec<u8>>>,
    tally: Arc<Count>,
}

impl Files {
    fn nodes(&self) -> Result<Arc<Vec<Node>>> {
        let mut nodes = lock(&self.nodes);
        if let Some(nodes) = &*nodes {
            return Ok(Arc::clone(nodes));
        }
        let cancel = CancelToken::new();
        let listed = Client::connect(self.cargo.server.clone(), &cancel, None).and_then(|mut client| tree(&mut client, &self.cargo.paths, &cancel));
        match listed {
            Ok(list) => Ok(Arc::clone(nodes.insert(Arc::new(list)))),
            Err(e) => {
                self.cargo.report.say(&self.cargo.ctx, e.to_string(), true);
                Err(STG_E_READFAULT.into())
            }
        }
    }

    fn holds(&self, format: &FORMATETC) -> bool {
        let f = &self.formats;
        let wanted = if format.cfFormat == f.contents { TYMED_ISTREAM } else { TYMED_HGLOBAL };
        let known = [f.names, f.contents, f.effect].contains(&format.cfFormat) || lock(&self.kept).contains_key(&format.cfFormat);
        known && format.tymed & wanted.0.cast_unsigned() != 0
    }

    fn data(&self, format: &FORMATETC) -> Result<STGMEDIUM> {
        if !self.holds(format) {
            return Err(DV_E_FORMATETC.into());
        }
        if format.cfFormat == self.formats.names {
            let bytes = descriptor(&self.nodes()?).map_err(|e| {
                self.cargo.report.say(&self.cargo.ctx, e, true);
                Error::from(STG_E_READFAULT)
            })?;
            return global_medium(&bytes);
        }
        if format.cfFormat == self.formats.effect {
            return global_medium(&DROPEFFECT_COPY.0.to_le_bytes());
        }
        if format.cfFormat != self.formats.contents {
            return global_medium(lock(&self.kept).get(&format.cfFormat).ok_or(DV_E_FORMATETC)?);
        }
        let nodes = self.nodes()?;
        let node = usize::try_from(format.lindex).ok().and_then(|i| nodes.get(i)).filter(|n| !n.is_dir).ok_or(DV_E_FORMATETC)?;
        let stream: IStream = FileStream {
            pull: Mutex::new(Pull::new(self.cargo.server.clone(), self.cargo.limits.clone(), node.remote.clone(), node.size)),
            node: node.clone(),
            cargo: self.cargo.clone(),
            tally: Arc::clone(&self.tally),
            ended: AtomicBool::new(false),
        }
        .into();
        Ok(STGMEDIUM { tymed: TYMED_ISTREAM.0.cast_unsigned(), u: STGMEDIUM_0 { pstm: ManuallyDrop::new(Some(stream)) }, pUnkForRelease: ManuallyDrop::new(None) })
    }
}

fn asked(format: *const FORMATETC) -> Result<FORMATETC> {
    // SAFETY: con trỏ do bên gọi COM trao, khác NULL thì trỏ tới một `FORMATETC` hợp lệ suốt lời gọi.
    unsafe { format.as_ref() }.copied().ok_or_else(|| DV_E_FORMATETC.into())
}

impl IDataObject_Impl for Files_Impl {
    fn GetData(&self, pformatetcin: *const FORMATETC) -> Result<STGMEDIUM> {
        self.data(&asked(pformatetcin)?)
    }

    fn GetDataHere(&self, _: *const FORMATETC, _: *mut STGMEDIUM) -> Result<()> {
        Err(E_NOTIMPL.into())
    }

    fn QueryGetData(&self, pformatetc: *const FORMATETC) -> HRESULT {
        if asked(pformatetc).is_ok_and(|f| self.holds(&f)) { S_OK } else { DV_E_FORMATETC }
    }

    fn GetCanonicalFormatEtc(&self, pformatectin: *const FORMATETC, pformatetcout: *mut FORMATETC) -> HRESULT {
        let Ok(mut format) = asked(pformatectin) else { return DV_E_FORMATETC };
        format.ptd = ptr::null_mut();
        // SAFETY: `pformatetcout` là chỗ ghi kết quả do bên gọi trao.
        unsafe { pformatetcout.write(format) };
        DATA_S_SAMEFORMATETC
    }

    fn SetData(&self, pformatetc: *const FORMATETC, pmedium: *const STGMEDIUM, frelease: BOOL) -> Result<()> {
        let format = asked(pformatetc)?;
        // SAFETY: `pmedium` hợp lệ suốt lời gọi; chỉ đọc nhánh `hGlobal` khi `tymed` nói đúng loại đó. `frelease` khác 0 nghĩa là
        // bên gọi đã giao quyền giải phóng cho ta, và ta giải phóng đúng một lần.
        unsafe {
            if (*pmedium).tymed == TYMED_HGLOBAL.0.cast_unsigned() {
                lock(&self.kept).insert(format.cfFormat, from_global((*pmedium).u.hGlobal));
            }
            if frelease.as_bool() {
                ReleaseStgMedium(pmedium.cast_mut());
            }
        }
        Ok(())
    }

    fn EnumFormatEtc(&self, dwdirection: u32) -> Result<IEnumFORMATETC> {
        if dwdirection != DATADIR_GET.0.cast_unsigned() {
            return Err(E_NOTIMPL.into());
        }
        let f = &self.formats;
        let all = [(f.names, TYMED_HGLOBAL), (f.contents, TYMED_ISTREAM), (f.effect, TYMED_HGLOBAL)].map(|(id, tymed)| FORMATETC {
            cfFormat: id,
            ptd: ptr::null_mut(),
            dwAspect: DVASPECT_CONTENT.0,
            lindex: -1,
            tymed: tymed.0.cast_unsigned(),
        });
        // SAFETY: Windows chép mảng ra ngay trong lời gọi.
        unsafe { SHCreateStdEnumFmtEtc(&all) }
    }

    fn DAdvise(&self, _: *const FORMATETC, _: u32, _: Ref<IAdviseSink>) -> Result<u32> {
        Err(OLE_E_ADVISENOTSUPPORTED.into())
    }

    fn DUnadvise(&self, _: u32) -> Result<()> {
        Err(OLE_E_ADVISENOTSUPPORTED.into())
    }

    fn EnumDAdvise(&self) -> Result<IEnumSTATDATA> {
        Err(OLE_E_ADVISENOTSUPPORTED.into())
    }
}

/// Nói với Explorer: cứ chép ở luồng của bạn, xong thì báo.
impl IDataObjectAsyncCapability_Impl for Files_Impl {
    fn SetAsyncMode(&self, fdoopasync: BOOL) -> Result<()> {
        self.tally.asynchronous.store(fdoopasync.as_bool(), Ordering::Relaxed);
        Ok(())
    }

    fn GetAsyncMode(&self) -> Result<BOOL> {
        Ok(self.tally.asynchronous.load(Ordering::Relaxed).into())
    }

    fn StartOperation(&self, _: Ref<IBindCtx>) -> Result<()> {
        self.tally.started.store(true, Ordering::Relaxed);
        self.tally.running.store(true, Ordering::Relaxed);
        Ok(())
    }

    fn InOperation(&self) -> Result<BOOL> {
        Ok(self.tally.running.load(Ordering::Relaxed).into())
    }

    fn EndOperation(&self, hresult: HRESULT, _: Ref<IBindCtx>, dweffects: u32) -> Result<()> {
        self.tally.running.store(false, Ordering::Relaxed);
        finished(&self.cargo, &self.tally, hresult.is_ok() && dweffects != 0);
        Ok(())
    }
}

fn finished(cargo: &Cargo, count: &Count, good: bool) {
    let (files, bytes) = (count.files.load(Ordering::Relaxed), count.bytes.load(Ordering::Relaxed));
    let done = format!("{} tệp, {}", group_digits(files), format_size(bytes));
    let text = if good { format!("Explorer đã chép xong {done} từ PS5") } else { format!("Explorer dừng chép giữa chừng, đã được {done}") };
    cargo.report.say(&cargo.ctx, text, !good);
}

/// Tạo dữ liệu kéo ở luồng MTA rồi trao cho luồng gọi một bản uỷ nhiệm.
fn proxy(cargo: Cargo) -> Result<(IDataObject, Arc<Count>)> {
    static MTA: Once = Once::new();
    let count = Arc::new(Count { asynchronous: AtomicBool::new(true), ..Count::default() });
    let (send, receive) = channel();
    let counted = Arc::clone(&count);
    thread::spawn(move || {
        // SAFETY: luồng mới, chưa vào khu COM nào. Lần đầu xin giữ khu MTA sống mãi, vì luồng này kết thúc trước khi Explorer đọc xong.
        let ready = unsafe {
            MTA.call_once(|| drop(CoIncrementMTAUsage()));
            CoInitializeEx(None, COINIT_MULTITHREADED).ok()
        };
        let stream = ready.and_then(|()| {
            let files: IDataObject = Files { cargo, formats: Formats::new(), nodes: Mutex::default(), kept: Mutex::default(), tally: counted }.into();
            // SAFETY: `files` là con trỏ COM hợp lệ của luồng này.
            unsafe { CoMarshalInterThreadInterfaceInStream(&IDataObject::IID, &files.cast::<IUnknown>()?) }
        });
        // Luồng (`IStream`) này sinh ra để chuyển giữa các luồng; gửi bằng con trỏ trần vì kiểu của nó không `Send`.
        let _ = send.send(stream.map(|s| s.into_raw().expose_provenance()));
    });
    let raw = receive.recv().map_err(|_| Error::from(E_OUTOFMEMORY))??;
    // SAFETY: con trỏ vừa nhận là của ta, chưa ai giải phóng; hàm dưới lấy bản uỷ nhiệm ra rồi giải phóng luồng, nên bọc trong
    // `ManuallyDrop` để không giải phóng lần hai.
    let object = unsafe {
        let stream = ManuallyDrop::new(IStream::from_raw(ptr::with_exposed_provenance_mut(raw)));
        CoGetInterfaceAndReleaseStream(&*stream)?
    };
    Ok((object, count))
}

// ── kéo ──

#[implement(IDropSource)]
struct Source;

impl IDropSource_Impl for Source_Impl {
    fn QueryContinueDrag(&self, fescapepressed: BOOL, grfkeystate: MODIFIERKEYS_FLAGS) -> HRESULT {
        if fescapepressed.as_bool() {
            DRAGDROP_S_CANCEL
        } else if grfkeystate.0 & MK_LBUTTON.0 == 0 {
            DRAGDROP_S_DROP
        } else {
            S_OK
        }
    }

    fn GiveFeedback(&self, _: DROPEFFECT) -> HRESULT {
        DRAGDROP_S_USEDEFAULTCURSORS
    }
}

/// Tạm gỡ chỗ nhận tệp thả của cửa sổ này: bản của winit chỉ biết tệp thật, và dừng cả chương trình nếu bị hỏi giao diện khác.
struct NoDrop {
    window: HWND,
    target: IDropTarget,
}

impl NoDrop {
    fn new(window: HWND) -> Option<Self> {
        // SAFETY: OLE cất con trỏ `IDropTarget` của cửa sổ trong thuộc tính này; đây là cửa sổ của chính luồng gọi, và `clone` giữ thêm
        // một lượt đếm trước khi gỡ.
        unsafe {
            let raw = GetPropW(window, w!("OleDropTargetInterface")).0;
            let target = IDropTarget::from_raw_borrowed(&raw)?.clone();
            RevokeDragDrop(window).ok()?;
            Some(Self { window, target })
        }
    }
}

impl Drop for NoDrop {
    fn drop(&mut self) {
        // SAFETY: cùng cửa sổ, cùng luồng, trả lại đúng nơi nhận đã gỡ.
        let _ = unsafe { RegisterDragDrop(self.window, &self.target) };
    }
}

fn drag(cargo: &Cargo) -> Result<()> {
    // SAFETY: chạy ở luồng giao diện, nơi winit đã gọi OleInitialize; các con trỏ COM đều còn sống suốt lời gọi.
    unsafe {
        let window = GetCapture();
        let (data, count) = proxy(cargo.clone())?;
        let source: IDropSource = Source.into();
        let quiet = NoDrop::new(window);
        let mut effect = DROPEFFECT_NONE;
        let result = DoDragDrop(&data, &source, DROPEFFECT_COPY, &raw mut effect);
        drop(quiet);
        // Lúc kéo, OLE giữ chuột nên cửa sổ không hề biết nút đã nhả: báo lại, không thì nó tưởng đang giữ mãi.
        let mut at = POINT::default();
        if !window.is_invalid() && GetCursorPos(&raw mut at).is_ok() && ScreenToClient(window, &raw mut at).as_bool() {
            let packed = isize::try_from((at.y << 16) | (at.x & 0xFFFF)).unwrap_or(0);
            let _ = PostMessageW(Some(window), WM_LBUTTONUP, WPARAM(0), LPARAM(packed));
        }
        result.ok()?;
        // Nơi nhận không chép ngầm: tới đây là đã xong.
        if result == DRAGDROP_S_DROP && effect != DROPEFFECT_NONE && !count.started.load(Ordering::Relaxed) {
            finished(cargo, &count, true);
        }
        Ok(())
    }
}

thread_local! {
    static NEXT: RefCell<Option<Cargo>> = const { RefCell::new(None) };
}

unsafe extern "system" fn run_next(_: HWND, _: u32, id: usize, _: u32) {
    // SAFETY: `id` là mã Windows vừa trao cho chính lần hẹn này.
    let _ = unsafe { KillTimer(None, id) };
    if let Some(cargo) = NEXT.take()
        && let Err(e) = drag(&cargo)
    {
        cargo.report.say(&cargo.ctx, format!("Không kéo ra ngoài được: {}", e.message()), true);
    }
}

/// Con trỏ đang ở trên cửa sổ của chương trình khác nằm đè lên cửa sổ này (đổi cửa sổ bằng Alt+Tab trong lúc kéo).
pub fn covered() -> bool {
    let mut at = POINT::default();
    // SAFETY: chỉ hỏi trạng thái, không giữ lại gì; `at` là chỗ ghi hợp lệ.
    unsafe {
        let window = GetCapture();
        !window.is_invalid() && GetCursorPos(&raw mut at).is_ok() && WindowFromPoint(at) != window
    }
}

/// Bắt đầu kéo ra ngoài cửa sổ. Gọi ở luồng giao diện, khi chuột còn đang giữ.
///
/// Việc kéo chiếm luồng cho tới lúc thả. Chạy nó từ hàng tin nhắn của Windows chứ không giữa lúc vẽ, để cửa sổ vẫn vẽ tiếp.
pub fn start(cargo: Cargo) {
    NEXT.set(Some(cargo));
    // SAFETY: hẹn giờ không gắn cửa sổ; `run_next` là hàm tĩnh và chạy ở chính luồng này.
    unsafe { SetTimer(None, 0, 0, Some(run_next)) };
}

#[cfg(test)]
#[path = "../../../../studio-core/tests/support/mod.rs"]
mod support;

#[cfg(test)]
mod tests {
    use std::{
        fs,
        path::Path,
        sync::atomic::Ordering::SeqCst,
        time::{Duration, Instant},
    };

    use windows::Win32::{
        Foundation::POINTL,
        System::Ole::OleInitialize,
        UI::{
            Shell::{BHID_SFUIObject, IShellItem, SHCreateItemFromParsingName},
            WindowsAndMessaging::{CreateWindowExW, DestroyWindow, DispatchMessageW, MSG, PM_REMOVE, PeekMessageW, WINDOW_EX_STYLE, WINDOW_STYLE},
        },
    };

    use super::{
        support::{Ps5, noise},
        *,
    };

    fn cargo(ps5: &Ps5, paths: &[&str]) -> Cargo {
        Cargo { server: ps5.server(), limits: Limits::default(), paths: paths.iter().map(|p| (*p).to_owned()).collect(), report: Report::default(), ctx: Context::default() }
    }

    fn format(id: u16, index: i32, tymed: windows::Win32::System::Com::TYMED) -> FORMATETC {
        FORMATETC { cfFormat: id, ptd: ptr::null_mut(), dwAspect: DVASPECT_CONTENT.0, lindex: index, tymed: tymed.0.cast_unsigned() }
    }

    /// Thả `data` vào thư mục `to` bằng đúng nơi nhận mà Explorer dùng, rồi chạy hàng tin nhắn tới khi có lời báo. Trả về lời báo
    /// và quãng dài nhất mà luồng này bị giữ lại.
    fn drop_into(to: &Path, data: &IDataObject, report: &Report) -> ((String, bool), Duration) {
        // SAFETY: luồng thử đã vào OLE; mọi con trỏ còn sống suốt các lời gọi.
        unsafe {
            let item: IShellItem = SHCreateItemFromParsingName(&HSTRING::from(to.as_os_str()), None).expect("thư mục");
            let target: IDropTarget = item.BindToHandler(None, &BHID_SFUIObject).expect("nơi nhận");
            let mut effect = DROPEFFECT_COPY;
            target.DragEnter(data, MK_LBUTTON, POINTL::default(), &raw mut effect).expect("vào");
            assert_eq!(effect, DROPEFFECT_COPY);
            target.DragOver(MK_LBUTTON, POINTL::default(), &raw mut effect).expect("qua");
            let (start, mut last, mut longest) = (Instant::now(), Instant::now(), Duration::ZERO);
            target.Drop(data, MODIFIERKEYS_FLAGS(0), POINTL::default(), &raw mut effect).expect("thả");
            loop {
                let mut message = MSG::default();
                while PeekMessageW(&raw mut message, None, 0, 0, PM_REMOVE).as_bool() {
                    DispatchMessageW(&raw const message);
                }
                longest = longest.max(last.elapsed());
                last = Instant::now();
                if let Some(said) = report.take().pop() {
                    return (said, longest);
                }
                assert!(start.elapsed() < Duration::from_secs(60), "Explorer chép mãi không xong");
                thread::sleep(Duration::from_millis(5));
            }
        }
    }

    #[test]
    fn explorer_copies_a_dropped_tree_without_blocking_the_window() {
        let (ps5, dir) = (Ps5::start(), tempfile::tempdir().expect("tạm"));
        let (big, small) = (noise(12_000_000), noise(70_001));
        for folder in ["/data/Trò chơi", "/data/Trò chơi/trong", "/data/Trò chơi/trong/cháu", "/data/Trò chơi/rỗng"] {
            ps5.mkdir(folder);
        }
        ps5.put("/data/Trò chơi/lớn.bin", &big);
        ps5.put("/data/Trò chơi/trong/cháu/nhỏ.bin", &small);
        ps5.put("/data/Trò chơi/trống.txt", b"");
        ps5.put("/data/lẻ.bin", &small);
        ps5.disk.slow.store(5, SeqCst);
        // SAFETY: luồng thử của riêng bài này, vào OLE đúng một lần.
        unsafe { OleInitialize(None) }.expect("OLE");
        let cargo = cargo(&ps5, &["/data/Trò chơi", "/data/lẻ.bin"]);
        let (data, count) = proxy(cargo.clone()).expect("dữ liệu kéo");
        let ((said, bad), longest) = drop_into(dir.path(), &data, &cargo.report);
        assert!(!bad, "{said}");
        assert!(said.contains("4 tệp, 11.6 MB"), "{said}");
        assert!(count.started.load(SeqCst), "Explorer phải chép ngầm");
        assert!(longest < Duration::from_millis(400), "luồng giao diện bị giữ {longest:?}");
        let read = |name: &str| fs::read(dir.path().join(name)).unwrap_or_else(|e| panic!("{name}: {e}"));
        assert!(read("Trò chơi/lớn.bin") == big && read("Trò chơi/trong/cháu/nhỏ.bin") == small && read("lẻ.bin") == small, "nội dung phải y nguyên");
        assert!(read("Trò chơi/trống.txt").is_empty());
        assert!(dir.path().join("Trò chơi/rỗng").is_dir());
        let modified = fs::metadata(dir.path().join("lẻ.bin")).and_then(|m| m.modified()).expect("giờ sửa");
        assert_eq!(jiff::Timestamp::try_from(modified).expect("giờ").to_string(), "2025-01-02T03:04:05Z");
    }

    /// Cửa sổ ẩn: không đụng tới chuột hay màn hình của người đang dùng máy.
    #[test]
    fn the_window_stops_taking_drops_only_while_dragging() {
        let dir = tempfile::tempdir().expect("tạm");
        // SAFETY: cửa sổ và nơi nhận đều của luồng này, huỷ khi xong.
        unsafe {
            OleInitialize(None).expect("OLE");
            let window = CreateWindowExW(WINDOW_EX_STYLE(0), w!("STATIC"), w!(""), WINDOW_STYLE(0), 0, 0, 9, 9, None, None, None, None).expect("cửa sổ");
            let registered = || GetPropW(window, w!("OleDropTargetInterface")).0;
            assert!(NoDrop::new(window).is_none(), "chưa có nơi nhận thì để yên");
            let item: IShellItem = SHCreateItemFromParsingName(&HSTRING::from(dir.path().as_os_str()), None).expect("thư mục");
            let target: IDropTarget = item.BindToHandler(None, &BHID_SFUIObject).expect("nơi nhận");
            RegisterDragDrop(window, &target).expect("đăng ký");
            assert_eq!(registered(), target.as_raw());
            let quiet = NoDrop::new(window).expect("gỡ được");
            assert!(registered().is_null());
            drop(quiet);
            assert_eq!(registered(), target.as_raw(), "phải trả lại đúng nơi nhận cũ");
            RevokeDragDrop(window).expect("gỡ");
            DestroyWindow(window).expect("huỷ");
        }
    }

    #[test]
    fn a_broken_connection_and_a_long_name_are_reported() {
        let ps5 = Ps5::start();
        ps5.put("/data/đứt.bin", &noise(900_000));
        ps5.cut("/data/đứt.bin", &[0, 0, 0, 0]);
        // SAFETY: luồng thử của riêng bài này, vào OLE đúng một lần.
        unsafe { OleInitialize(None) }.expect("OLE");
        let formats = Formats::new();
        let broken = cargo(&ps5, &["/data/đứt.bin"]);
        let (data, _) = proxy(broken.clone()).expect("dữ liệu kéo");
        // SAFETY: `medium` do ta giải phóng đúng một lần; vùng đọc rộng đúng cỡ đã báo.
        let code = unsafe {
            let mut medium = data.GetData(&format(formats.contents, 0, TYMED_ISTREAM)).expect("tệp");
            let stream = (*medium.u.pstm).clone().expect("luồng");
            let mut buf = vec![0_u8; 900_000];
            let code = stream.Read(buf.as_mut_ptr().cast(), 900_000, None);
            drop(stream);
            ReleaseStgMedium(&raw mut medium);
            code
        };
        assert!(code.is_err(), "đứt hẳn thì phải báo lỗi, không được đưa tệp thiếu");
        assert!(broken.report.take().iter().any(|(text, bad)| *bad && text.contains("đứt.bin")));

        let long = format!("/data/{}", "a".repeat(240));
        ps5.mkdir(&long);
        ps5.put(&format!("{long}/{}", "b".repeat(40)), b"x");
        let cargo = cargo(&ps5, &[&long]);
        let (data, _) = proxy(cargo.clone()).expect("dữ liệu kéo");
        // SAFETY: con trỏ định dạng sống suốt lời gọi.
        assert!(unsafe { data.GetData(&format(formats.names, -1, TYMED_HGLOBAL)) }.is_err());
        assert!(cargo.report.take().iter().any(|(text, bad)| *bad && text.contains("quá dài")));
    }
}
