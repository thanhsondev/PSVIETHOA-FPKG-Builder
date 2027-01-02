//! Phần PlayGo của dự án GP5: danh sách chunk, ngôn ngữ và kịch bản. Nguồn còn bảng PlayGo thì giữ đúng bố cục gốc,
//! không thì chia chunk dự phòng như script của bộ công cụ SDK.

use std::{fs, path::Path};

use super::{
    casefold::fold,
    json::Json,
    playgo_source::{self, MAX_CHUNKS, MAX_SCENARIOS, SourceLayout},
};
use crate::Result;

/// Bảng ngôn ngữ của Sony: chỉ số là số bit tính từ bit 63.
pub const LANGUAGES: [&str; 31] = [
    "ja-JP", "en-US", "fr-FR", "es-ES", "de-DE", "it-IT", "nl-NL", "pt-PT", "ru-RU", "ko-KR", "zh-Hant", "zh-Hans", "fi-FI", "sv-SE", "da-DK", "no-NO", "pl-PL", "pt-BR", "en-GB",
    "tr-TR", "es-419", "ar-AE", "fr-CA", "cs-CZ", "hu-HU", "el-GR", "ro-RO", "th-TH", "vi-VN", "id-ID", "uk-UA",
];
pub(super) const DEFAULT_CHUNKS: usize = 100;
pub(super) const PAYLOAD_SIZE: u64 = 1 << 20;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Chunk {
    pub label: String,
    pub languages: String,
    /// Chunk gốc không tên, không ngôn ngữ: chỉ tính vào số chunk, không khai trong GP5.
    pub declared: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Scenario {
    pub id: usize,
    pub kind: String,
    pub label: String,
    pub initial: usize,
    pub chunks: Vec<usize>,
}

/// Tệp giữ chỗ 1 MiB không nén.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Payload {
    pub rel: String,
    pub chunk: usize,
}

#[derive(Debug)]
pub(super) struct PlayGo {
    pub chunks: Vec<Chunk>,
    pub scenarios: Vec<Scenario>,
    pub default_scenario: usize,
    pub languages: String,
    pub default_language: String,
    pub scenario_json: String,
    pub payloads: Vec<Payload>,
    pub source: Option<SourceLayout>,
}

impl PlayGo {
    /// Bố cục cho `sce_sys`; vấn đề của bảng gốc được ghi vào `log`, không dừng việc đóng gói.
    /// `only` không rỗng thì chia chunk theo các ngôn ngữ này, không dùng bảng gốc.
    pub(super) fn plan(sce_sys: &Path, language: &str, chunks: usize, only: &[String], log: &mut Vec<String>) -> Result<Self> {
        let mut count = chunks.clamp(1, MAX_CHUNKS);
        let mut source = None;
        // Đọc lỗi thì coi như không có bảng: đã có bố cục dự phòng.
        if only.is_empty()
            && let Ok(table) = fs::read(sce_sys.join("playgo-chunk.dat"))
        {
            match playgo_source::chunk_count(&table) {
                Err(why) => log.push(format!("! PlayGo: {why}; chia {count} chunk dự phòng.")),
                Ok(n) => {
                    count = n;
                    match playgo_source::read_layout(sce_sys, &table, n, log)? {
                        Ok(layout) => source = layout.filter(|l| !l.languages().is_empty()),
                        Err(why) => log.push(format!("! PlayGo: {why}; mọi tệp vào chunk 0.")),
                    }
                }
            }
        }
        let chosen: Vec<_> = LANGUAGES.into_iter().filter(|l| only.iter().any(|o| o.eq_ignore_ascii_case(l))).collect();
        let layout_languages = if chosen.is_empty() { source.as_ref().map(SourceLayout::languages) } else { Some(chosen) };
        let table = Scenarios::load(&sce_sys.join("playgo-scenario.json"), language, layout_languages.as_deref(), log);
        Ok(Self::build(table, count, source, log))
    }

    fn build(table: Scenarios, count: usize, source: Option<SourceLayout>, log: &mut Vec<String>) -> Self {
        let all = table.languages.join(" ");
        let every: Vec<_> = (0..count).collect();
        let mut payloads = Vec::new();
        let mut originals = None;
        let chunks = if let Some(source) = &source {
            originals = source.scenarios.as_ref().filter(|s| s.len() == table.entries.len());
            if source.scenarios.is_some() && originals.is_none() {
                log.push("! PlayGo: số kịch bản trong bảng gốc và playgo-scenario.json khác nhau, mỗi kịch bản gồm mọi chunk.".to_owned());
            }
            let chunk = |c: &playgo_source::SourceChunk| Chunk {
                label: c.label.clone(),
                languages: if c.languages.is_empty() { all.clone() } else { c.languages.join(" ") },
                declared: !c.label.is_empty() || !c.languages.is_empty(),
            };
            source.chunks.iter().map(chunk).collect()
        } else {
            // Ngôn ngữ thứ i vào chunk i; thiếu chunk thì các ngôn ngữ cuối dùng chung chunk cuối.
            let place = |i: usize| (i + 1).min(count - 1);
            payloads = table.languages.iter().enumerate().map(|(i, l)| Payload { rel: format!("playgo-languages/{:02}-{}.bin", i + 1, safe_name(l)), chunk: place(i) }).collect();
            every
                .iter()
                .map(|id| {
                    let own: Vec<_> = table.languages.iter().enumerate().filter(|(i, _)| place(*i) == *id).map(|(_, l)| l.as_str()).collect();
                    Chunk { label: format!("Chunk #{id}"), languages: if own.is_empty() { all.clone() } else { own.join(" ") }, declared: true }
                })
                .collect()
        };
        // Mọi chunk đều "initial": gói FPKG cài trọn, không có phần tải sau.
        let scenario =
            |(id, kind, title): (usize, String, String)| Scenario { id, kind, label: originals.map_or(title, |o| o[id].label.clone()), initial: count, chunks: every.clone() };
        let scenarios = table.entries.into_iter().map(scenario).collect();
        Self {
            chunks,
            scenarios,
            default_scenario: table.default_id,
            languages: all,
            default_language: table.default_language,
            scenario_json: table.json.to_python() + "\n",
            payloads,
            source,
        }
    }

    /// Chunk của tệp theo bảng gốc, kèm mã băm tìm thấy. PNG trong sce_sys có thể nằm trong bảng dưới tên DDS.
    pub(super) fn source_chunk(&self, rel: &str) -> Option<(usize, u64)> {
        let source = self.source.as_ref()?;
        let find = |path: &str| {
            let hash = source.hash(path);
            source.files.get(&hash).map(|chunk| (*chunk, hash))
        };
        let lower = fold(rel);
        find(rel).or_else(|| if lower.starts_with("sce_sys/") && lower.ends_with(".png") { find(&format!("{}.dds", &rel[..rel.len() - 4])) } else { None })
    }
}

fn safe_name(language: &str) -> String {
    language.chars().map(|c| if c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '-') { c } else { '_' }).collect()
}

/// "0-31 33 32".
pub(super) fn ranges(ids: &[usize]) -> String {
    ids.chunk_by(|a, b| *b == a + 1)
        .map(|run| match run {
            [first, .., last] => format!("{first}-{last}"),
            [only] => only.to_string(),
            [] => String::new(),
        })
        .collect::<Vec<_>>()
        .join(" ")
}

pub(super) fn default_scenario_json(language: &str) -> Json {
    let text = Json::obj([("title", "Scenario #0".into()), ("description", "Default play scenario".into())]);
    Json::obj([
        ("chunkDefaultLanguage", language.into()),
        ("chunkSupportedLanguages", Json::Arr(vec![language.into()])),
        ("scenarioCount", 1.into()),
        ("scenarioDefaultId", 0.into()),
        ("scenarioDefaultLanguage", language.into()),
        ("scenarios", Json::Arr(vec![Json::obj([("id", 0.into()), ("type", "playmode".into()), (language, text)])])),
    ])
}

fn canonical(language: &str) -> Option<&'static str> {
    let wanted = fold(language.trim());
    LANGUAGES.into_iter().find(|l| fold(l) == wanted)
}

fn known(language: &str) -> Result<&'static str, String> {
    canonical(language).ok_or_else(|| format!("ngôn ngữ lạ '{language}'"))
}

/// playgo-scenario.json đã kiểm tra.
struct Scenarios {
    json: Json,
    languages: Vec<String>,
    default_id: usize,
    default_language: String,
    /// Số thứ tự, kiểu, tên.
    entries: Vec<(usize, String, String)>,
}

impl Scenarios {
    fn load(path: &Path, language: &str, selected: Option<&[&str]>, log: &mut Vec<String>) -> Self {
        let fallback = canonical(language).unwrap_or("en-US");
        let read = || -> Result<Self, String> {
            let json = match fs::read(path) {
                Ok(bytes) => Json::parse(&bytes)?,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => default_scenario_json(fallback),
                Err(e) => return Err(e.to_string()),
            };
            Self::check(json, selected)
        };
        read()
            .or_else(|why| {
                log.push(format!("! PlayGo: không dùng được playgo-scenario.json ({why}), thay bằng kịch bản mặc định."));
                Self::check(default_scenario_json(fallback), selected)
            })
            // `fallback` luôn nằm trong bảng ngôn ngữ nên kịch bản mặc định luôn hợp lệ.
            .unwrap_or_else(|_| Self {
                json: default_scenario_json(fallback),
                languages: vec![fallback.to_owned()],
                default_id: 0,
                default_language: fallback.to_owned(),
                entries: vec![(0, "playmode".to_owned(), "Scenario #0".to_owned())],
            })
    }

    fn check(mut json: Json, selected: Option<&[&str]>) -> Result<Self, String> {
        let int = |key: &str| json.get(key).and_then(Json::as_int).and_then(|n| usize::try_from(n).ok());
        let count = int("scenarioCount").filter(|n| (1..=MAX_SCENARIOS).contains(n)).ok_or("scenarioCount sai")?;
        let default_id = int("scenarioDefaultId").filter(|n| *n < count).ok_or("scenarioDefaultId sai")?;
        let language = known(json.str_at("scenarioDefaultLanguage").filter(|s| !s.trim().is_empty()).ok_or("thiếu scenarioDefaultLanguage")?)?;
        let list = json.get("scenarios").and_then(Json::as_arr).filter(|s| s.len() == count).ok_or("danh sách kịch bản không khớp")?;
        let mut entries: Vec<(usize, String, String)> = Vec::with_capacity(count);
        for scenario in list {
            let id = scenario.get("id").and_then(Json::as_int).and_then(|n| usize::try_from(n).ok()).filter(|n| *n < count).ok_or("id kịch bản sai")?;
            if entries.iter().any(|(other, ..)| *other == id) {
                return Err("id kịch bản trùng nhau".into());
            }
            let kind = scenario.str_at("type").filter(|s| !s.trim().is_empty()).ok_or("kịch bản thiếu type")?;
            let text = scenario.get(language).filter(|t| t.is_obj()).ok_or_else(|| format!("kịch bản {id} thiếu phần {language}"))?;
            let title = text.str_at("title").map(str::trim).filter(|s| !s.is_empty());
            entries.push((id, kind.to_owned(), title.map_or_else(|| format!("Scenario #{id}"), str::to_owned)));
        }
        entries.sort_by_key(|(id, ..)| *id);
        if let Some(selected) = selected {
            select_languages(&mut json, language, selected);
        }
        let default_language = match json.get("chunkDefaultLanguage") {
            None => language,
            Some(v) => known(v.as_str().filter(|s| !s.trim().is_empty()).ok_or("chunkDefaultLanguage sai")?)?,
        };
        let languages = Self::supported(&json, default_language)?;
        if (1..languages.len()).any(|i| languages[..i].contains(&languages[i])) {
            return Err("chunkSupportedLanguages có mục trùng".into());
        }
        if !languages.contains(&default_language) {
            return Err("chunkDefaultLanguage không nằm trong chunkSupportedLanguages".into());
        }
        Ok(Self { languages: languages.into_iter().map(str::to_owned).collect(), default_id, default_language: default_language.to_owned(), entries, json })
    }

    fn supported(json: &Json, default_language: &'static str) -> Result<Vec<&'static str>, String> {
        match json.get("chunkSupportedLanguages") {
            // Tệp cũ không có danh sách: gom mọi ngôn ngữ có trong các kịch bản.
            None | Some(Json::Null) => {
                let mut found = vec![default_language];
                for scenario in json.get("scenarios").and_then(Json::as_arr).unwrap_or_default() {
                    let Json::Obj(items) = scenario else { continue };
                    for language in items.iter().filter(|(_, v)| v.is_obj()).filter_map(|(k, _)| canonical(k)) {
                        if !found.contains(&language) {
                            found.push(language);
                        }
                    }
                }
                Ok(found)
            }
            Some(Json::Arr(list)) if !list.is_empty() => list.iter().map(|v| known(v.as_str().ok_or("chunkSupportedLanguages sai")?)).collect(),
            Some(_) => Err("chunkSupportedLanguages sai".into()),
        }
    }
}

/// Ghi danh sách ngôn ngữ của bố cục gốc; ngôn ngữ mặc định cũ giữ lại nếu còn trong danh sách.
fn select_languages(json: &mut Json, scenario_language: &str, selected: &[&str]) {
    let old = match json.get("chunkDefaultLanguage") {
        None => canonical(scenario_language),
        Some(v) => v.as_str().and_then(canonical),
    };
    let default = old.filter(|l| selected.contains(l)).or_else(|| selected.contains(&"en-US").then_some("en-US")).or_else(|| selected.first().copied()).unwrap_or("en-US");
    json.set("chunkSupportedLanguages", Json::Arr(selected.iter().map(|l| (*l).into()).collect()));
    json.set("chunkDefaultLanguage", default.into());
}

#[cfg(test)]
mod tests {
    use super::*;

    fn plan(scenario: Option<&str>, chunks: usize) -> (PlayGo, Vec<String>) {
        let t = tempfile::tempdir().expect("tạm");
        if let Some(s) = scenario {
            fs::write(t.path().join("playgo-scenario.json"), s).expect("ghi");
        }
        let mut log = Vec::new();
        (PlayGo::plan(t.path(), "ja-JP", chunks, &[], &mut log).expect("lập"), log)
    }

    #[test]
    fn no_tables_means_generated_chunks() {
        let (p, log) = plan(None, 100);
        assert_eq!((p.chunks.len(), p.default_language.as_str(), p.languages.as_str()), (100, "ja-JP", "ja-JP"));
        assert_eq!(p.payloads, [Payload { rel: "playgo-languages/01-ja-JP.bin".into(), chunk: 1 }]);
        assert_eq!(ranges(&p.scenarios[0].chunks), "0-99");
        assert!(log.is_empty());
    }

    #[test]
    fn chosen_languages_replace_the_source_table() {
        let t = tempfile::tempdir().expect("tạm");
        fs::write(t.path().join("playgo-chunk.dat"), b"bang goc").expect("ghi");
        let mut log = Vec::new();
        let p = PlayGo::plan(t.path(), "ja-JP", 10, &["fr-fr".into(), "en-US".into()], &mut log).expect("lập");
        assert_eq!((p.languages.as_str(), p.default_language.as_str(), p.chunks.len()), ("en-US fr-FR", "en-US", 10));
        assert!(p.source.is_none() && log.is_empty());
    }

    #[test]
    fn languages_share_the_last_chunk_when_there_are_too_few() {
        let s = r#"{"scenarioCount":1,"scenarioDefaultId":0,"scenarioDefaultLanguage":"EN-us","chunkSupportedLanguages":["en-us","fr-FR","de-DE"],
            "scenarios":[{"id":0,"type":"playmode","en-US":{"title":" Story "}}]}"#;
        let (p, log) = plan(Some(s), 2);
        assert_eq!(p.payloads.iter().map(|x| x.chunk).collect::<Vec<_>>(), [1, 1, 1]);
        assert_eq!((p.chunks[0].languages.as_str(), p.chunks[1].languages.as_str()), ("en-US fr-FR de-DE", "en-US fr-FR de-DE"));
        assert_eq!((p.scenarios[0].label.as_str(), log.len()), ("Story", 0));
    }

    #[test]
    fn broken_scenario_file_falls_back_with_a_note() {
        for bad in ["", "[]", r#"{"scenarioCount":9}"#, r#"{"scenarioCount":1,"scenarioDefaultId":0,"scenarioDefaultLanguage":"xx-YY","scenarios":[{}]}"#] {
            let (p, log) = plan(Some(bad), 3);
            assert_eq!((p.scenarios.len(), log.len()), (1, 1), "{bad}");
        }
    }

    #[test]
    fn chunk_ranges() {
        assert_eq!(ranges(&[0, 1, 2, 5, 4, 7, 8]), "0-2 5 4 7-8");
        assert_eq!(ranges(&[]), "");
    }
}
