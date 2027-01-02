//! Gắn biểu tượng và thông tin phiên bản vào tệp exe, để Explorer và thanh tác vụ hiện đúng logo.

fn main() -> std::io::Result<()> {
    println!("cargo:rerun-if-changed=assets/studio.ico");
    winresource::WindowsResource::new()
        .set_icon("assets/studio.ico")
        .set("ProductName", "PSVIETHOA STUDIO")
        .set("FileDescription", "PSVIETHOA STUDIO")
        .set("CompanyName", "PSVIETHOA.COM")
        .compile()
}
