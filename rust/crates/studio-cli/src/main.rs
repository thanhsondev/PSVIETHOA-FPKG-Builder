//! `studio-cli`: mọi việc của Studio bằng dòng lệnh. Tên lệnh và dạng in ra giữ như bản C#.

mod console;
mod dl0;
mod ftp;
mod install;
mod pkg4;
mod pkg5;
mod save;
mod zstd;

use std::process::ExitCode;

use clap::{Parser, Subcommand};
use studio_core::job::CancelToken;

#[derive(Parser)]
#[command(name = "studio-cli", version, about = "PSVIETHOA STUDIO: dòng lệnh")]
struct Cli {
    #[command(subcommand)]
    command: Command,
}

#[derive(Subcommand)]
enum Command {
    #[command(flatten)]
    Zstd(zstd::Command),
    #[command(flatten)]
    Install(install::Command),
    #[command(flatten)]
    Ftp(ftp::Command),
    #[command(flatten)]
    Dl0(dl0::Command),
    #[command(flatten)]
    Pkg4(pkg4::Command),
    #[command(flatten)]
    Pkg5(pkg5::Command),
    #[command(flatten)]
    Save(save::Command),
}

const EXIT_CANCELLED: u8 = 130;

fn main() -> ExitCode {
    let cli = Cli::parse();
    let cancel = CancelToken::new();
    let on_ctrl_c = cancel.clone();
    if let Err(e) = ctrlc::set_handler(move || on_ctrl_c.cancel()) {
        eprintln!("! Không bắt được Ctrl+C: {e}");
    }
    let result = match cli.command {
        Command::Zstd(command) => zstd::run(command, &cancel),
        Command::Install(command) => install::run(command, &cancel),
        Command::Ftp(command) => ftp::run(command, &cancel),
        Command::Dl0(command) => dl0::run(command, &cancel),
        Command::Pkg4(command) => pkg4::run(command, &cancel),
        Command::Pkg5(command) => pkg5::run(command, &cancel),
        Command::Save(command) => save::run(command, &cancel),
    };
    match result {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("LỖI: {e}");
            if e.is_cancelled() { ExitCode::from(EXIT_CANCELLED) } else { ExitCode::FAILURE }
        }
    }
}
