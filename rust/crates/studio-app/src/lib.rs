//! Giao diện PSVIETHOA STUDIO. Chỉ vẽ và gom lựa chọn; mọi việc thật nằm ở `studio-core`.

mod app;
mod badge;
mod components;
mod cx;
mod jobs;
mod kit;
mod nav;
mod options;
mod pages;
mod pending;
mod place;
mod settings;
mod sidebar;
mod theme;
mod work;

pub use app::{App, run};
pub use nav::Route;
