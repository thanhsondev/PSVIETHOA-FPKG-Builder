//! Các lệnh `save-*`: đổi chủ save PS4 / PS5.

use std::{fs, path::PathBuf};

use clap::{Args, Subcommand};
use studio_core::{
    Error, Result,
    job::CancelToken,
    save::{self, Count, Kind, Options, SaveSfo},
};

use crate::console;

#[derive(Subcommand)]
pub enum Command {
    /// Xem một tệp hay thư mục là loại save nào, đang của ai
    #[command(name = "save-info")]
    Info { path: PathBuf },
    /// Đổi chủ save. Save còn mã hoá cần PS5 đang chạy garlic-savemgr
    #[command(name = "save-resign")]
    Resign(Resign),
    /// Liệt kê user trên PS5
    #[command(name = "save-users")]
    Users(Machine),
    /// Liệt kê save trên PS5
    #[command(name = "save-list")]
    List(Machine),
    /// Chép save của user khác trên cùng máy sang user này
    #[command(name = "save-transfer")]
    Transfer(Transfer),
    /// Nạp garlic-savemgr.elf vào PS5 qua elfldr
    #[command(name = "save-elf")]
    Elf(Elf),
}

#[derive(Args)]
pub struct Machine {
    #[arg(long, default_value = "192.168.1.2")]
    host: String,
    #[arg(long, default_value_t = save::GARLIC_PORT)]
    port: u16,
}

#[derive(Args)]
pub struct Target {
    #[command(flatten)]
    machine: Machine,
    /// PSN Account ID, 16 ký tự hex
    #[arg(long)]
    account: String,
    /// USER ID trên máy, 8 ký tự hex
    #[arg(long)]
    user: Option<String>,
}

#[derive(Args)]
pub struct Resign {
    #[arg(required = true)]
    paths: Vec<PathBuf>,
    #[command(flatten)]
    target: Target,
    /// Đổi luôn mã game (CUSAxxxxx / PPSAxxxxx)
    #[arg(long)]
    title: Option<String>,
    /// Chép kết quả vào PS5; save đang có trên máy được sao lưu về PC trước
    #[arg(long)]
    install: bool,
}

#[derive(Args)]
pub struct Transfer {
    #[command(flatten)]
    target: Target,
    /// USER ID đang giữ save
    #[arg(long)]
    from: String,
    #[arg(long)]
    title: String,
    /// Tên save, như `save-list` in ra
    #[arg(long)]
    name: String,
}

#[derive(Args)]
pub struct Elf {
    /// Mặc định dùng bản có sẵn trong chương trình
    file: Option<PathBuf>,
    #[command(flatten)]
    machine: Machine,
    #[arg(long, default_value_t = save::ELF_LOADER_PORT)]
    loader_port: u16,
}

impl Machine {
    fn options(&self) -> Options {
        Options { port: self.port, ..Options::new(0, &self.host) }
    }
}

impl Target {
    fn options(&self) -> Result<Options> {
        let account = save::parse_account(&self.account).ok_or_else(|| Error::invalid("Account ID phải có đúng 16 ký tự hex."))?;
        let user = self.user.as_deref().map(|u| save::parse_user(u).ok_or_else(|| Error::invalid("User ID phải có đúng 8 ký tự hex."))).transpose()?;
        Ok(Options { account, user: user.unwrap_or_default(), ..self.machine.options() })
    }
}

pub fn run(command: Command, cancel: &CancelToken) -> Result<()> {
    match command {
        Command::Info { path } => info(&path),
        Command::Resign(args) => resign(&args, cancel),
        Command::Users(machine) => {
            for user in console::with(cancel, |ctx| save::users(&machine.options(), ctx))? {
                println!("{:08x}  {}", user.id, user.name);
            }
            Ok(())
        }
        Command::List(machine) => {
            for s in console::with(cancel, |ctx| save::remote_saves(&machine.options(), ctx))? {
                println!("{}  {}  {}  {}{}", s.user, s.title_id, s.kind, s.name, if s.backup { "  (bản dự phòng)" } else { "" });
            }
            Ok(())
        }
        Command::Transfer(args) => {
            let options = args.target.options()?;
            console::with(cancel, |ctx| {
                let same = |a: &str, b: &str| a.eq_ignore_ascii_case(b);
                let list = save::remote_saves(&options, ctx)?;
                let source = list.iter().find(|s| same(&s.user, &args.from) && same(&s.title_id, &args.title) && s.name == args.name);
                save::transfer(source.ok_or_else(|| Error::invalid("Không thấy save này trên máy. Xem `save-list`."))?, &options, ctx)
            })
        }
        Command::Elf(args) => {
            let elf = match &args.file {
                Some(file) => fs::read(file).map_err(|source| Error::Io { what: file.display().to_string(), source })?,
                None => studio_tools::garlic()?,
            };
            let up = console::with(cancel, |ctx| save::send_elf(&args.machine.options(), args.loader_port, &elf, ctx))?;
            println!("{}", if up { "garlic-savemgr đã chạy." } else { "Đã gửi, nhưng garlic-savemgr chưa trả lời." });
            Ok(())
        }
    }
}

fn info(path: &std::path::Path) -> Result<()> {
    let kind = match save::classify(path) {
        Kind::Folder => "Thư mục",
        Kind::Zip => "ZIP",
        Kind::Ps5Image => "Save PS5 còn mã hoá",
        Kind::Ps4Image if save::key_of(path).is_none() => "Save PS4 còn mã hoá, THIẾU tệp khoá .bin",
        Kind::Ps4Image => "Save PS4 còn mã hoá",
        Kind::Ps4Key => "Tệp khoá của save PS4",
        Kind::Param => "param.sfo",
        Kind::Other => "Không phải save",
    };
    println!("Loại:        {kind}");
    if save::classify(path) == Kind::Param {
        let raw = fs::read(path).map_err(|source| Error::Io { what: path.display().to_string(), source })?;
        let sfo = SaveSfo::parse(raw)?;
        println!("Máy:         {}", if sfo.is_ps5() { "PS5" } else { "PS4" });
        println!("ACCOUNT_ID:  {}", sfo.account().map_or_else(|| "không có".to_owned(), |a| format!("{a:016x}")));
        for key in ["TITLE_ID", "SAVEDATA_DIRECTORY", "MAINTITLE", "SUBTITLE"] {
            println!("{:<13}{}", format!("{key}:"), sfo.text(key).unwrap_or_default());
        }
    }
    println!("Cần PS5:     {}", if save::needs_console(path, false) { "có" } else { "không" });
    Ok(())
}

fn resign(args: &Resign, cancel: &CancelToken) -> Result<()> {
    let title = args.title.as_deref().map(|t| save::parse_title(t).ok_or_else(|| Error::invalid("Title ID phải có dạng CUSAxxxxx hoặc PPSAxxxxx."))).transpose()?;
    let options = Options { title, install: args.install, ..args.target.options()? };
    if options.install && options.user == 0 {
        return Err(Error::invalid("Chép vào máy cần --user. Xem `save-users`."));
    }
    let mut total = Count::default();
    for path in &args.paths {
        println!("=== {} ===", path.display());
        let count = console::with(cancel, |ctx| save::process(path, &options, ctx))?;
        total.ok += count.ok;
        total.failed += count.failed;
    }
    println!("Xong: {} thành công, {} thất bại", total.ok, total.failed);
    if total.failed == 0 { Ok(()) } else { Err(Error::invalid("Có save không làm được.")) }
}
