//! Dự án GP4 cho `orbis-pub-cmd`, và cách chia PlayGo mà cả hai lõi đóng gói dùng chung.

use std::{collections::HashMap, fmt::Write as _, fs, path::Path};

use super::{
    native::playgo::PlayGo,
    source::{Files, Folder},
};
use crate::{Error, Result, error::IoContext as _, job::JobCtx, text::fold_case};

const MAX_CHUNKS: u32 = 8192;

/// Chia phần cài đặt PlayGo, giữ như gói gốc khi còn dấu vết.
#[derive(Debug, Default)]
pub(super) struct Playgo {
    /// Thẻ `chunk_info` đã dựng sẵn.
    info: String,
    /// Thuộc tính riêng của từng tệp, theo tên đã `fold_case`.
    files: HashMap<String, Kept>,
}

/// Những gì dự án cũ nói về một tệp.
#[derive(Debug, Default)]
pub(super) struct Kept {
    /// Các thuộc tính giữ nguyên, dạng XML.
    text: String,
    pub chunks: Option<String>,
    pub compress: Option<bool>,
}

impl Playgo {
    /// `projects`: có dùng tệp `.gp4` nằm trong thư mục game hay không.
    pub(super) fn read(folder: &Folder, content_id: &str, projects: bool, ctx: JobCtx) -> Result<Self> {
        if projects {
            let dir = &folder.image;
            for path in fs::read_dir(dir).at(dir)?.flatten().map(|e| e.path()).filter(|p| p.extension().is_some_and(|e| e.eq_ignore_ascii_case("gp4"))) {
                if let Some(found) = fs::read_to_string(&path).ok().and_then(|text| Self::from_project(&text, content_id)) {
                    ctx.log(format!("Giữ cách chia PlayGo của {}.", path.display()));
                    return Ok(found);
                }
            }
        }
        let count = match folder.metadata("playgo-manifest.xml") {
            Some(path) => chunk_count(&fs::read_to_string(&path).at(&path)?).ok_or_else(|| Error::corrupt(format!("{} bị hỏng.", path.display())))?,
            None => 1,
        };
        Ok(Self::whole(count))
    }

    /// `count` chunk, máy cài đủ hết rồi mới cho chạy.
    fn whole(count: u32) -> Self {
        let mut info = format!("<chunk_info chunk_count=\"{count}\" scenario_count=\"1\"><chunks>");
        for i in 0..count {
            let _ = write!(info, "<chunk id=\"{i}\" label=\"Chunk #{i}\"/>");
        }
        let range = if count == 1 { "0".to_owned() } else { format!("0-{}", count - 1) };
        let _ = write!(
            info,
            "</chunks><scenarios default_id=\"0\"><scenario id=\"0\" type=\"sp\" initial_chunk_count=\"{count}\" label=\"Scenario #0\">{range}</scenario></scenarios></chunk_info>"
        );
        Self { info, files: HashMap::new() }
    }

    fn from_project(text: &str, content_id: &str) -> Option<Self> {
        let doc = roxmltree::Document::parse(text.trim_start_matches('\u{feff}')).ok()?;
        let find = |node: roxmltree::Node<'_, '_>, name: &str| node.children().find(|c| c.has_tag_name(name)).map(|n| n.id());
        let volume = doc.get_node(find(doc.root_element(), "volume")?)?;
        let package = doc.get_node(find(volume, "package")?)?;
        let info = doc.get_node(find(volume, "chunk_info")?)?;
        if package.attribute("content_id") != Some(content_id) || find(info, "chunks").is_none() {
            return None;
        }
        let files = doc.descendants().filter(|n| n.has_tag_name("file")).filter_map(|file| {
            let kept = file.attributes().filter(|a| matches!(a.name(), "chunks" | "pfs_compression" | "align" | "layer_no"));
            let text = kept.fold(String::new(), |t, a| t + &attribute(a.name(), a.value()));
            let compress = file.attribute("pfs_compression").map(|v| v.eq_ignore_ascii_case("enable"));
            Some((fold_case(&file.attribute("targ_path")?.replace('\\', "/")), Kept { text, chunks: file.attribute("chunks").map(str::to_owned), compress }))
        });
        Some(Self { files: files.collect(), info: doc.input_text()[info.range()].to_owned() })
    }

    pub(super) fn native(&self) -> Result<PlayGo> {
        PlayGo::parse(&self.info)
    }

    pub(super) fn kept(&self, target: &str) -> Option<&Kept> {
        self.files.get(&fold_case(target))
    }
}

fn chunk_count(manifest: &str) -> Option<u32> {
    let doc = roxmltree::Document::parse(manifest.trim_start_matches('\u{feff}')).ok()?;
    let count = doc.descendants().find(|n| n.has_tag_name("chunk_info")).and_then(|n| n.attribute("chunk_count")).map_or(Ok(1), str::parse).ok()?;
    (1..=MAX_CHUNKS).contains(&count).then_some(count)
}

fn attribute(name: &str, value: &str) -> String {
    let mut out = format!(" {name}=\"");
    for c in value.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '"' => out.push_str("&quot;"),
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

pub(super) struct Project<'a> {
    pub volume_type: &'a str,
    /// Thuộc tính của thẻ `package`.
    pub package: &'a [(&'a str, &'a str)],
    pub playgo: Option<&'a Playgo>,
    pub files: &'a Files,
    /// Đường dẫn đưa cho chương trình, đã đổi sang ASCII khi cần.
    pub tool_path: &'a dyn Fn(&Path) -> String,
}

impl Project<'_> {
    pub(super) fn to_xml(&self) -> String {
        let package = self.package.iter().map(|(k, v)| attribute(k, v)).collect::<String>();
        let now = jiff::Zoned::now().strftime("%Y-%m-%d %H:%M:%S").to_string();
        let mut out = String::from("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<psproject fmt=\"gp4\" version=\"0990\">\n<volume>\n");
        let info = self.playgo.map_or("", |p| p.info.as_str());
        let _ = writeln!(out, "<volume_type>{}</volume_type>\n<volume_ts>{now}</volume_ts>\n<package{package}/>\n{info}</volume>\n<files img_no=\"0\">", self.volume_type);
        for f in self.files.iter() {
            let own = self.playgo.and_then(|p| p.kept(&f.target)).map_or("", |k| k.text.as_str());
            // Không có dòng này thì gói to bằng cả thư mục nguồn.
            let packed = if own.contains(" pfs_compression=") { "" } else { " pfs_compression=\"enable\"" };
            let _ = writeln!(out, "<file{}{}{own}{packed}/>", attribute("targ_path", &f.target), attribute("orig_path", &(self.tool_path)(&f.path)));
        }
        out.push_str("</files>\n<rootdir>");
        self.directories(&mut out);
        out.push_str("</rootdir>\n</psproject>\n");
        out
    }

    /// Tệp đã xếp theo tên nên các tệp cùng thư mục luôn đứng cạnh nhau.
    fn directories(&self, out: &mut String) {
        let mut open: Vec<&str> = Vec::new();
        for f in self.files.iter() {
            let mut dirs: Vec<_> = f.target.split('/').collect();
            dirs.pop();
            let same = open.iter().zip(&dirs).take_while(|(a, b)| fold_case(a) == fold_case(b)).count();
            for _ in same..open.len() {
                out.push_str("</dir>");
            }
            open.truncate(same);
            for dir in &dirs[same..] {
                let _ = write!(out, "<dir{}>", attribute("targ_name", dir));
                open.push(dir);
            }
        }
        open.iter().for_each(|_| out.push_str("</dir>"));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn project_lists_files_and_nested_directories_once() {
        let t = tempfile::tempdir().expect("tạm");
        let one = t.path().join("a&b");
        fs::write(&one, b"12").expect("ghi");
        let mut files = Files::default();
        for name in ["eboot.bin", "Data/x/1", "data/x/2", "Data-2/3", "data/z", "sce_sys/param.sfo"] {
            files.put(name, &one).expect("thêm");
        }
        let playgo = Playgo::from_project(
            r#"<psproject><volume><package content_id="ID"/><chunk_info chunk_count="2"><chunks/></chunk_info></volume><files><file targ_path="DATA\z" chunks="1" pfs_compression="disable" orig_path="q"/></files></psproject>"#,
            "ID",
        )
        .expect("đọc");
        let project = Project { volume_type: "pkg_ps4_app", package: &[("content_id", "ID")], playgo: Some(&playgo), files: &files, tool_path: &|_| r"D:\a&b".into() };
        let xml = project.to_xml();
        let doc = roxmltree::Document::parse(&xml).expect("XML hợp lệ");
        let dirs: Vec<_> = doc.descendants().filter(|n| n.has_tag_name("dir")).filter_map(|n| n.attribute("targ_name")).collect();
        assert_eq!(dirs, ["Data-2", "Data", "x", "sce_sys"]);
        let kept = doc.descendants().find(|n| n.attribute("targ_path") == Some("data/z")).expect("có");
        assert_eq!((kept.attribute("chunks"), kept.attribute("pfs_compression"), kept.attribute("orig_path")), (Some("1"), Some("disable"), Some(r"D:\a&b")));
        assert!(xml.contains(r#"<chunk_info chunk_count="2"><chunks/></chunk_info>"#));
        assert!(Playgo::from_project("<psproject/>", "ID").is_none());
    }

    #[test]
    fn manifest_chunk_count_is_limited() {
        assert_eq!(chunk_count("<a><chunk_info chunk_count=\"7\"/></a>"), Some(7));
        assert_eq!(chunk_count("<a/>"), Some(1));
        assert_eq!(chunk_count("<a><chunk_info chunk_count=\"0\"/></a>"), None);
        assert!(Playgo::whole(3).info.contains(">0-2<"));
    }
}
