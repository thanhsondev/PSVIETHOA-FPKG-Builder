//! Nhìn vào ổ của PS5 qua FTP: đã cài gì trước đó, và gói mới đã cài xong chưa.

use std::{collections::BTreeMap, time::Instant};

use jiff::Timestamp;

use super::{Ctx, Options, PackageInfo, human};
use crate::{Error, Result, job::CancelToken, net::ftp};

/// Ổ trong, ổ M.2, ổ USB.
const ROOTS: [&str; 3] = ["", "/mnt/ext0", "/mnt/ext1"];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Stamp {
    pub size: u64,
    pub modified: Option<Timestamp>,
}

pub(super) type Snapshot = BTreeMap<String, Stamp>;

pub(super) fn connect(options: &Options, cancel: &CancelToken) -> Result<ftp::Client> {
    ftp::Client::connect(ftp::Server::anonymous(&options.host, options.ftp_port), cancel, None)
}

fn snapshot(client: &mut ftp::Client, package: &PackageInfo) -> Result<Snapshot> {
    let mut found = Snapshot::new();
    for kind in ["app", "patch"] {
        for root in ROOTS {
            let path = format!("{root}/user/{kind}/{}/{kind}.pkg", package.title_id);
            if let Some(size) = client.size(&path)?.filter(|s| *s > 0) {
                let modified = client.modified(&path)?;
                found.insert(path, Stamp { size, modified });
            }
        }
    }
    Ok(found)
}

/// Bản đang cài. `None` nếu không vào được FTP: vẫn cài được, chỉ không tự xác nhận được.
pub(super) fn preflight(options: &Options, package: &PackageInfo, ctx: Ctx<'_>) -> Result<Option<Snapshot>> {
    if package.title_id.is_empty() {
        return Ok(None);
    }
    let looked = connect(options, ctx.cancel).and_then(|mut client| {
        let before = snapshot(&mut client, package)?;
        let mut mounted = None;
        for link in ["mount.lnk", "mount_img.lnk"] {
            if client.size(&format!("/user/app/{}/{link}", package.title_id))?.is_some() {
                mounted = Some(link);
            }
        }
        Ok((before, mounted))
    });
    match looked {
        Ok((_, Some(link))) if !options.force => Err(Error::invalid(format!(
            "{} đang được ShadowMount+ mount từ image ({link}). Cài đè lên đó sẽ hỏng; gỡ mount trước, hoặc bật \"Cài cả khi đang mount\" nếu chắc chắn.",
            package.title_id
        ))),
        Ok((before, _)) => Ok(Some(before)),
        Err(Error::Cancelled) => Err(Error::Cancelled),
        Err(e) => {
            ctx.log(format!("[!] Không vào được FTP {}:{} ({e}) — bỏ qua kiểm bản cũ và xác nhận cuối.", options.host, options.ftp_port));
            Ok(None)
        }
    }
}

/// Sony ghi lại gói khi cài nên không so nội dung được. Coi là xong khi app.pkg / patch.pkg khác lúc trước,
/// có app.json bên cạnh, và đứng yên qua hai lần đo. `None` = quá hạn chờ.
pub(super) fn wait_until_installed(options: &Options, package: &PackageInfo, before: &Snapshot, cancel: &CancelToken, waiting: impl Fn(String)) -> Result<Option<String>> {
    let since = Instant::now();
    let mut previous = Snapshot::new();
    while since.elapsed() < options.timing.verify_limit {
        let status = match look(options, package, before, cancel) {
            Ok((fresh, ready)) => {
                if fresh == previous
                    && let Some(path) = ready
                {
                    return Ok(Some(path));
                }
                let seen: Vec<String> = fresh.iter().map(|(p, s)| format!("{p} {}", human(s.size))).collect();
                previous = fresh;
                if seen.is_empty() { "chưa thấy bản mới".to_owned() } else { seen.join(", ") }
            }
            Err(Error::Cancelled) => return Err(Error::Cancelled),
            Err(e) => format!("FTP: {e}"),
        };
        waiting(format!("Chờ PS5 ghi xong... {} s  {status}", since.elapsed().as_secs()));
        cancel.sleep(options.timing.verify_every)?;
    }
    Ok(None)
}

/// Những file khác với lúc trước, và file đã có đủ bảng mô tả đi kèm.
fn look(options: &Options, package: &PackageInfo, before: &Snapshot, cancel: &CancelToken) -> Result<(Snapshot, Option<String>)> {
    let mut client = connect(options, cancel)?;
    let mut fresh = snapshot(&mut client, package)?;
    fresh.retain(|path, stamp| before.get(path) != Some(stamp));
    for path in fresh.keys() {
        let dir = path.rsplit_once('/').map_or("", |(dir, _)| dir);
        let described = path.ends_with("/patch.pkg") || client.size(&format!("{dir}/app.json"))?.is_some_and(|s| s > 0);
        if described {
            let ready = Some(path.clone());
            return Ok((fresh, ready));
        }
    }
    Ok((fresh, None))
}
