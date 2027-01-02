//! Chunk và kịch bản PlayGo của GP4; ghi ra `playgo-chunk.dat` và `playgo-manifest.xml` như chương trình của Sony.
#![expect(clippy::cast_possible_truncation, reason = "số chunk, kịch bản và đoạn đều dưới 65536 (kiểm tra lúc đọc)")]

use std::{collections::BTreeSet, fmt::Write as _};

use roxmltree::Node;

use super::params::PLAYGO_SDK_VERSION;
use crate::{
    Error, Result,
    bytes::{put_u16, put_u32, put_u64},
};

/// Mã ngôn ngữ của GP4 → bit trong language_mask (bit cao nhất là ngôn ngữ 0).
const LANGUAGES: [&str; 30] = [
    "ja", "en-US", "fr", "es-ES", "de", "it", "nl", "pt-PT", "ru", "ko", "zh-Hant", "zh-Hans", "fi", "sv", "da", "no", "pl", "pt-BR", "en-GB", "tr", "es-LA", "ar", "fr-CA", "cs",
    "hu", "el", "ro", "th", "vi", "id",
];
/// Ngôn ngữ do game tự đặt: user00–user14, từ bit 48.
const FIRST_USER: usize = 48;
const USERS: usize = 15;

/// Một đoạn liên tục của gói thuộc cùng các chunk: khoảng khối 64 KiB trong PKG và trong ảnh PFS bên trong, dạng (đầu, số khối).
#[derive(Debug, Clone)]
pub(super) struct Extent {
    pub chunks: Vec<u16>,
    pub package: (u64, u64),
    pub image: (u64, u64),
}

struct Chunk {
    label: String,
    languages: u64,
    layer: u8,
}

struct Scenario {
    id: u16,
    kind: &'static str,
    initial: u16,
    label: String,
    chunks: Vec<u16>,
}

pub(in crate::ps4) struct PlayGo {
    /// Chỉ số trong danh sách là số chunk.
    chunks: Vec<Chunk>,
    scenarios: Vec<Scenario>,
    default_scenario: u16,
    /// Phiên bản hệ thống tối thiểu theo các ngôn ngữ game hỗ trợ: 5.00 cho cs, hu, el, ro, th, vi, id; 2.00 cho ar, fr-CA và ngôn ngữ tự đặt.
    /// `playgo-chunk.dat` dùng định dạng cùng số.
    pub required_version: u32,
}

fn invalid(what: &str, value: impl std::fmt::Display) -> Error {
    Error::invalid(format!("Cách chia PlayGo không hợp lệ: {what} = \"{value}\"."))
}

impl Default for PlayGo {
    fn default() -> Self {
        let scenario = Scenario { id: 0, kind: "sp", initial: 1, label: "Scenario #0".into(), chunks: vec![0] };
        Self { chunks: vec![Chunk { label: "Chunk #0".into(), languages: u64::MAX, layer: 0 }], scenarios: vec![scenario], default_scenario: 0, required_version: 0x0100_0000 }
    }
}

impl PlayGo {
    /// Đọc thẻ `chunk_info` của GP4.
    pub(in crate::ps4) fn parse(info: &str) -> Result<Self> {
        let doc = roxmltree::Document::parse(info).map_err(|e| invalid("chunk_info", e))?;
        let info = doc.root_element();
        let child = |name: &str| info.children().find(|n| n.has_tag_name(name));
        let count = info.attribute("chunk_count").map_or(Ok(1), str::parse::<u64>).map_err(|e| invalid("chunk_count", e))?.clamp(1, 0xFFFF) as u16;
        let list = child("chunks");
        // Chunk có ngôn ngữ mặc định nhận luôn mọi ngôn ngữ game không hỗ trợ.
        let attribute = |name: &str| list.and_then(|l| l.attribute(name)).filter(|v| !v.trim().is_empty());
        let supported = attribute("supported_languages").map(mask).transpose()?;
        let fallback = attribute("default_language").map_or(Ok(u64::MAX), mask)?;
        let unsupported = supported.map_or(0, |m| !m);
        // Số chunk khai nhiều hơn danh sách: phần thiếu là chunk rỗng không nhãn.
        let mut chunks: Vec<Option<Chunk>> = (0..count).map(|_| None).collect();
        for node in list.into_iter().flat_map(|l| l.children()).filter(|n| n.has_tag_name("chunk")) {
            let id = number(node, "id")?;
            let slot = chunks.get_mut(usize::from(id)).filter(|c| c.is_none()).ok_or_else(|| invalid("chunk id", id))?;
            let languages = node.attribute("languages").filter(|v| !v.trim().is_empty()).map_or(Ok(u64::MAX), mask)?;
            *slot = Some(Chunk {
                label: node.attribute("label").unwrap_or_default().to_owned(),
                languages: if languages & fallback != 0 { languages | unsupported } else { languages },
                layer: node.attribute("layer_no").map_or(Ok(0), str::parse).map_err(|e| invalid("layer_no", e))?,
            });
        }
        let wanted = info.attribute("scenario_count").map_or(Ok(1), str::parse::<usize>).map_err(|e| invalid("scenario_count", e))?;
        let list = child("scenarios");
        let mut scenarios = Vec::new();
        for node in list.into_iter().flat_map(|l| l.children()).filter(|n| n.has_tag_name("scenario")) {
            let kind = match node.attribute("type").unwrap_or("sp").trim() {
                "sp" => "sp",
                "mp" => "mp",
                other => return Err(invalid("scenario type", other)),
            };
            let initial = number(node, "initial_chunk_count")?;
            if !(1..=count).contains(&initial) {
                return Err(invalid("initial_chunk_count", initial));
            }
            // Kịch bản phải có đủ mọi chunk: chunk thiếu được nối vào cuối.
            let mut listed = parse_list(node.text().unwrap_or_default())?;
            if let Some(c) = listed.iter().find(|c| **c >= count) {
                return Err(invalid("scenario", c));
            }
            let own: BTreeSet<u16> = listed.iter().copied().collect();
            listed.extend((0..count).filter(|c| !own.contains(c)));
            scenarios.push(Scenario { id: number(node, "id")?, kind, initial, label: node.attribute("label").unwrap_or_default().to_owned(), chunks: listed });
        }
        scenarios.sort_by_key(|s| s.id);
        if !(1..=2).contains(&wanted) || scenarios.len() != wanted {
            return Err(invalid("scenario_count", wanted));
        }
        let default_scenario = list.and_then(|l| l.attribute("default_id")).map_or(Ok(0), str::parse).map_err(|e| invalid("default_id", e))?;
        if scenarios.iter().all(|s| s.id != default_scenario) {
            return Err(invalid("default_id", default_scenario));
        }
        let chunks = chunks.into_iter().map(|c| c.unwrap_or(Chunk { label: String::new(), languages: u64::MAX, layer: 0 })).collect();
        Ok(Self { chunks, scenarios, default_scenario, required_version: needed_version(supported.unwrap_or(0)) })
    }

    /// Chunk của một tệp ("0", "0 2", "1-3"); không ghi thì là chunk 0.
    pub(in crate::ps4) fn file_chunks(&self, text: Option<&str>) -> Result<Vec<u16>> {
        let Some(text) = text.filter(|t| !t.trim().is_empty()) else { return Ok(vec![0]) };
        let chunks: BTreeSet<u16> = parse_list(text)?.into_iter().collect();
        if chunks.last().is_some_and(|c| usize::from(*c) < self.chunks.len()) { Ok(chunks.into_iter().collect()) } else { Err(invalid("chunks", text)) }
    }

    /// Bản update không được bớt chunk hay đổi số kịch bản so với `playgo-chunk.dat` của base.
    ///
    /// Trả về (số chunk của base, số chunk mới) khi bản update thêm chunk: được phép, nhưng nên nhắc.
    pub(super) fn check_against(&self, base: &[u8]) -> Result<Option<(usize, usize)>> {
        let Some(head) = base.get(..16) else { return Ok(None) };
        let (chunks, scenarios) = (usize::from(crate::bytes::u16_at(head, 10)), usize::from(crate::bytes::u16_at(head, 14)));
        if self.chunks.len() < chunks {
            return Err(Error::invalid(format!("Update chỉ có {} chunk PlayGo, base có {chunks}: update không được bớt chunk.", self.chunks.len())));
        }
        if self.scenarios.len() != scenarios {
            return Err(Error::invalid(format!("Update có {} kịch bản PlayGo, base có {scenarios}: hai bên phải bằng nhau.", self.scenarios.len())));
        }
        Ok((self.chunks.len() > chunks).then_some((chunks, self.chunks.len())))
    }

    /// `playgo-chunk.dat`. `sdk` = 0 khi SDK thấp hơn 3.00 (định dạng cũ không ghi phiên bản).
    pub(super) fn chunk_dat(&self, content_id: &str, extents: &[Extent], sdk: u32, patchgo: bool) -> Vec<u8> {
        let own: Vec<Vec<usize>> = (0..self.chunks.len() as u16).map(|c| (0..extents.len()).filter(|i| extents[*i].chunks.contains(&c)).collect()).collect();
        let (chunk_labels, chunk_label_at) = labels(self.chunks.iter().map(|c| c.label.as_str()));
        let (scenario_labels, scenario_label_at) = labels(self.scenarios.iter().map(|s| s.label.as_str()));
        let mut position = 0x100;
        let mut section = |size: usize| {
            let at = position;
            position = (position + size).next_multiple_of(16);
            (at, size)
        };
        let chunk_attributes = section(32 * self.chunks.len());
        let chunk_list = section(2 * own.iter().map(Vec::len).sum::<usize>());
        let chunk_text = section(chunk_labels.len());
        let package_extents = section(16 * extents.len());
        let image_extents = section(16 * extents.len());
        let scenario_attributes = section(32 * self.scenarios.len());
        let scenario_list = section(2 * self.scenarios.iter().map(|s| s.chunks.len()).sum::<usize>());
        let scenario_text = section(scenario_labels.len());
        let mut data = vec![0u8; position];
        data[..4].copy_from_slice(b"plgo");
        let format = self.required_version.max(if sdk == 0 { 0 } else { PLAYGO_SDK_VERSION });
        put_u16(&mut data, 4, if format >= 0x0200_0000 { (format >> 12) as u16 } else { 0 });
        put_u16(&mut data, 8, 1);
        put_u16(&mut data, 10, self.chunks.len() as u16);
        put_u16(&mut data, 12, extents.len() as u16);
        put_u16(&mut data, 14, self.scenarios.len() as u16);
        put_u32(&mut data, 16, position as u32);
        put_u16(&mut data, 20, self.default_scenario);
        put_u16(&mut data, 22, if patchgo { 5 } else { 1 });
        put_u32(&mut data, 24, sdk);
        data[0x20..0x40].fill(0xFF);
        data[0x40..0x40 + content_id.len()].copy_from_slice(content_id.as_bytes());
        for (i, (at, size)) in [chunk_attributes, chunk_list, chunk_text, package_extents, scenario_attributes, scenario_list, scenario_text, image_extents].into_iter().enumerate()
        {
            put_u32(&mut data, 0xC0 + 8 * i, at as u32);
            put_u32(&mut data, 0xC4 + 8 * i, size as u32);
        }
        let mut listed = 0;
        for (i, (chunk, own)) in self.chunks.iter().zip(&own).enumerate() {
            let at = chunk_attributes.0 + 32 * i;
            data[at..at + 3].copy_from_slice(&[0x80, chunk.layer, 3]);
            put_u16(&mut data, at + 14, own.len() as u16);
            put_u64(&mut data, at + 16, chunk.languages);
            put_u32(&mut data, at + 24, 2 * listed as u32);
            put_u32(&mut data, at + 28, chunk_label_at[i]);
            for extent in own {
                put_u16(&mut data, chunk_list.0 + 2 * listed, *extent as u16);
                listed += 1;
            }
        }
        data[chunk_text.0..][..chunk_labels.len()].copy_from_slice(&chunk_labels);
        for (i, extent) in extents.iter().enumerate() {
            for (section, (start, count)) in [(package_extents.0, extent.package), (image_extents.0, extent.image)] {
                put_u64(&mut data, section + 16 * i, start << 16);
                put_u64(&mut data, section + 16 * i + 8, count << 16);
            }
        }
        listed = 0;
        for (i, scenario) in self.scenarios.iter().enumerate() {
            let at = scenario_attributes.0 + 32 * i;
            data[at] = if scenario.kind == "sp" { 1 } else { 2 };
            put_u16(&mut data, at + 20, scenario.initial);
            put_u16(&mut data, at + 22, scenario.chunks.len() as u16);
            put_u32(&mut data, at + 24, 2 * listed as u32);
            put_u32(&mut data, at + 28, scenario_label_at[i]);
            for chunk in &scenario.chunks {
                put_u16(&mut data, scenario_list.0 + 2 * listed, *chunk);
                listed += 1;
            }
        }
        data[scenario_text.0..][..scenario_labels.len()].copy_from_slice(&scenario_labels);
        data
    }

    pub(super) fn manifest(&self) -> Vec<u8> {
        let mut xml =
            String::from("\u{feff}<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\r\n<psproject fmt=\"playgo-manifest\" version=\"0990\">\r\n  <volume>\r\n");
        let _ = write!(xml, "    <chunk_info chunk_count=\"{}\" scenario_count=\"{}\">\r\n", self.chunks.len(), self.scenarios.len());
        let _ = write!(xml, "      <scenarios default_id=\"{}\">\r\n", self.default_scenario);
        for s in &self.scenarios {
            let (label, list) = (escape(&s.label), compact(&s.chunks));
            let _ = write!(xml, "        <scenario id=\"{}\" type=\"{}\" initial_chunk_count=\"{}\" label=\"{label}\">{list}</scenario>\r\n", s.id, s.kind, s.initial);
        }
        xml.push_str("      </scenarios>\r\n    </chunk_info>\r\n  </volume>\r\n</psproject>\r\n");
        xml.into_bytes()
    }
}

fn number(node: Node, name: &str) -> Result<u16> {
    let text = node.attribute(name).unwrap_or_default();
    text.parse().map_err(|_| invalid(name, text))
}

fn parse_list(text: &str) -> Result<Vec<u16>> {
    let mut out = Vec::new();
    for part in text.split([' ', '\t', '\r', '\n', ',']).filter(|p| !p.is_empty()) {
        let (from, to) = part.split_once('-').unwrap_or((part, part));
        let range = from.parse::<u16>().ok().zip(to.parse::<u16>().ok()).filter(|(from, to)| from <= to);
        let (from, to) = range.ok_or_else(|| invalid("danh sách chunk", part))?;
        out.extend(from..=to);
    }
    Ok(out)
}

/// Danh sách chunk viết gọn như công cụ của Sony: dãy tăng liền nhau thành "đầu-cuối".
fn compact(chunks: &[u16]) -> String {
    let runs = chunks.chunk_by(|a, b| a.checked_add(1) == Some(*b)).filter_map(|run| Some((*run.first()?, *run.last()?)));
    runs.map(|(first, last)| if first == last { first.to_string() } else { format!("{first}-{last}") }).collect::<Vec<_>>().join(" ")
}

fn mask(languages: &str) -> Result<u64> {
    let index = |language: &str| {
        let user = || language.strip_prefix("user").filter(|n| n.len() == 2).and_then(|n| n.parse::<usize>().ok()).filter(|n| *n < USERS).map(|n| FIRST_USER + n);
        LANGUAGES.iter().position(|l| *l == language).or_else(user).ok_or_else(|| invalid("languages", languages))
    };
    languages.split([' ', ',']).filter(|l| !l.is_empty()).try_fold(0, |mask, language| Ok(mask | 1 << (63 - index(language)?)))
}

fn needed_version(supported: u64) -> u32 {
    let range = |first: usize, count: usize| ((1u64 << count) - 1) << (64 - first - count);
    if supported & range(23, 7) != 0 {
        0x0500_0000
    } else if supported & (range(21, 2) | range(FIRST_USER, USERS)) != 0 {
        0x0200_0000
    } else {
        0x0100_0000
    }
}

/// Các nhãn nối liền kèm NUL, và vị trí từng nhãn.
fn labels<'a>(all: impl Iterator<Item = &'a str>) -> (Vec<u8>, Vec<u32>) {
    let (mut text, mut at) = (Vec::new(), Vec::new());
    for label in all {
        at.push(text.len() as u32);
        text.extend_from_slice(label.as_bytes());
        text.push(0);
    }
    (text, at)
}

fn escape(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\t' | '\n' | '\r' => {
                let _ = write!(out, "&#x{:X};", u32::from(c));
            }
            c => out.push(c),
        }
    }
    out
}
