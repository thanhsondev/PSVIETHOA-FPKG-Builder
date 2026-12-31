# PSVIETHOA · Cài lên PS5

Tiện ích bắt lượt tải tệp `.pkg` như một trình quản lý tải xuống: bấm nút tải trên trang web là ứng dụng PSVIETHOA bật lên, hiện ảnh bìa, tên game, phiên bản, cỡ và hỏi **Cài luôn lên PS5?** PS5 tải thẳng từ link, máy tính không phải tải về trước. Chỉ nhận tệp `.pkg` của PS4 và PS5; tệp khác và bộ cài `.pkg` của macOS thì trình duyệt tải như thường. Tiện ích không bao giờ tự cài.

## Cài tiện ích

1. Mở trang **Cài game** trong PSVIETHOA, bấm **Thêm**, chọn **Bắt link từ trình duyệt** rồi mở thư mục tiện ích. Giữ nguyên thư mục đó.
2. Với Chrome, Edge, Brave, Opera, Vivaldi, Cốc Cốc hoặc Chromium, mở trang quản lý tiện ích theo bảng dưới đây. Bật **Chế độ dành cho nhà phát triển**, chọn **Tải tiện ích đã giải nén** và chọn thư mục `extension`.
3. Với Firefox 140 trở lên, mở `about:debugging#/runtime/this-firefox`, chọn **Tải tiện ích tạm thời** rồi chọn `extension-firefox/manifest.json`. Cần tải lại sau khi khởi động lại Firefox. Safari không hỗ trợ tiện ích này.
4. Mở tiện ích, chọn **Kết nối** rồi xác nhận tên trình duyệt trong PSVIETHOA. Chỉ cho phép khi chính bạn vừa yêu cầu kết nối. Có thể thu hồi từng trình duyệt trong ứng dụng.

## Dùng

- **Bấm nút tải trên trang web.** Trong hộp hỏi, chọn **Cài lên PS5**, **Để vào danh sách** (chưa cài gì) hoặc **Tải bằng trình duyệt**. Đang có gói khác cài thì gói mới xếp ngay sau.
- **Dán link** vào ô trên cùng của tiện ích, hoặc bấm chuột phải vào link và chọn **Cài lên PS5 bằng PSVIETHOA**. Link là một trang tải chứ không phải tệp thì tiện ích bảo mở trang đó rồi bấm nút tải.
- Tắt bắt tệp cho một trang hoặc mọi trang bằng công tắc trong tiện ích.
- Tệp cần đăng nhập: mở đúng trang tải tệp, bật **Dùng phiên đăng nhập của trang** rồi đồng ý cấp quyền.
- Tiện ích dùng chung số phiên bản với ứng dụng. Ứng dụng lên bản mới thì tự ghi tiện ích mới vào thư mục cũ và tiện ích tự nạp lại một lần.

- **Máy có IDM hay trình quản lý tải khác:** link gói vẫn vào PSVIETHOA. Tiện ích dừng yêu cầu ngay khi máy chủ trả lời bằng một gói, trước khi trình duyệt tạo lượt tải, nên các chương trình kia không kịp giành. Trang web đang xem đứng yên; thẻ mở ra chỉ để tải thì tự đóng. Cần Chrome, Edge… bản 128 trở lên.
- Đuôi `.pkg` không cần có trong link: tiện ích đọc tên tệp mà máy chủ trả về.

Lượt tải không bao giờ mất: ứng dụng không đọc được link, bị tắt giữa chừng, hay tiến trình nền của tiện ích bị dừng, thì trình duyệt tải tiếp hoặc tải lại đúng tệp đó.

| Trình duyệt / Browser | Trang tiện ích / Extensions page |
| --- | --- |
| Chrome, Chromium | `chrome://extensions` |
| Edge | `edge://extensions` |
| Brave | `brave://extensions` |
| Opera | `opera://extensions` |
| Vivaldi | `vivaldi://extensions` |
| Cốc Cốc | `coccoc://extensions` |
| Firefox | `about:debugging#/runtime/this-firefox` |

## Quyền truy cập / Permissions

| Quyền / Permission | Mục đích | Purpose |
| --- | --- | --- |
| `downloads` | Xem tên tệp, tạm dừng, tiếp tục tải hoặc huỷ và xoá mục đã được ứng dụng nhận. | Inspect names, pause and resume downloads, and cancel and erase only accepted items. |
| `contextMenus` | Thêm lệnh gửi khi bấm chuột phải. | Add the link context menu command. |
| `storage` | Lưu khoá ghép đôi và lựa chọn bắt tệp của người dùng trong hồ sơ trên máy này. | Keep the pairing key and user preferences in this browser profile. |
| `activeTab` | Cho phép đọc trang hiện tại khi người dùng mở tiện ích. | Grant temporary access to the active tab on opening the popup. |
| `scripting` | Tìm liên kết trên trang khi mở tiện ích. | Run a one-time link scan on opening the popup. |
| `alarms` | Giữ kết nối, hỏi lại lựa chọn của bạn và phục hồi lượt tải nếu tiến trình nền bị trình duyệt dừng. | Report presence, ask for your choice again and recover downloads if the browser stops the background worker. |
| `declarativeNetRequest`, `webRequest` (Chromium) | Dừng yêu cầu vừa được trả lời bằng một gói và biết địa chỉ, tên, cỡ của gói đó. Câu trả lời khác không bị đụng tới. | Stop a request that was just answered with a package, and learn its address, name and size. Other answers are left alone. |
| Mọi trang HTTP(S) (Chromium) | Nhận ra gói ở bất kỳ trang tải nào, và liên lạc với ứng dụng ở `127.0.0.1`. Firefox chỉ xin `127.0.0.1`. | Recognise packages on any host, and talk to the app on `127.0.0.1`. Firefox asks for `127.0.0.1` only. |
| `cookies`, không bắt buộc | Chỉ xin khi bật dùng phiên đăng nhập. Chỉ lấy cookie áp dụng cho liên kết trên trang đã cho phép. | Requested only when enabling sign-in for a site. Read cookies applicable to that download URL on the approved site. |

## Install and use

The extension catches the download of a `.pkg` file like a download manager: press the download button of a web page and the app comes up with the cover, name, version and size of the game and asks whether to install it on the PS5. The console then downloads straight from the link. It takes PS4 and PS5 packages only. Everything else, macOS `.pkg` installers included, stays with the browser. Nothing is ever installed without your click.

1. On the *Install* page press *Add*, choose *Catch links from the browser* and open the extension folder. Leave it in place.
2. For Chromium browsers open the page in the table, enable **Developer mode**, choose **Load unpacked** and select the `extension` folder. For Firefox 140 or later choose **Load Temporary Add-on** on the debugging page and select `extension-firefox/manifest.json`. Load it again after restarting Firefox. Safari cannot load this extension.
3. Open the popup, choose **Connect** and approve the browser in the app. Approve only requests you made yourself. Each browser can be forgotten in the app.
4. Press a download button, paste a link into the popup, or right-click a link and choose **Install on PS5 with PSVIETHOA**. In the question choose *Install on PS5*, *Add to list* or *Download in browser*.
5. For files behind a sign-in open the page that hosts the file, enable **Use this site’s sign-in** and grant access.

The extension carries the version of the app. When the app is updated it writes the new extension into the same folder, and the extension reloads itself once.

## Download safety and privacy

The extension sends HTTP requests only to `127.0.0.1`, trying ports 19700 through 19703 in order. When a paired app is closed, a caught download wakes it with `psviethoa://install`; that address carries no link. A link you send by hand may travel as `psviethoa://install?url=<encoded URL>` when it has no query string and no site sign-in. On Linux run the supplied `install-desktop-entry.sh` once, and again after moving the app.

The receiver accepts only the expected Host and extension origins. A browser proposes a random key during pairing. Approval records the key in a user-only app data file, and the extension keeps it in local browser storage. Each later request is authenticated with HMAC-SHA256. The extension verifies a signed response before sending the download details. A browser name in an approval prompt is a label provided by the extension.

The app keeps the signed URL and download headers in memory. It uses the browser user agent and a referrer stripped of query and fragment on the original origin only. Cookies supplied by the browser are further restricted to the original path. These details never go to the console. The extension skips private browsing.

The file name decides whether a download is caught: the one the server gives in `Content-Disposition`, or the last part of the final address. In Chromium 128 or later a rule matches that answer and stops the request before the browser creates a download, so other download managers cannot take it. With the app running, the request is redirected to `/caught` on its port, which answers "204 No Content" and leaves the page as it is; with the app closed, it is blocked, the tab goes back and the app is started. What the extension keeps about such a link stays in the memory of the browser. Elsewhere the browser's own download is watched: the app answers at once from name, size and address, the browser stops its download, and only then the app reads the first part of the package. The extension keeps asking for your choice and never decides for you, however long it takes; what it keeps for that is the browser's download number and a random catch number, not the address. *Download in browser*, a link the app cannot read, or an app that has gone away for 30 seconds gives the file back: the extension downloads the final address again, once, and does not ask the first address a second time, because many hosts allow only one request there. When Firefox cannot safely resume a download, it keeps downloading while the app looks.

## Source

No build step, downloaded scripts or JavaScript dependencies are needed. Chromium loads this directory directly. For Firefox use a copy of this directory with `manifest.firefox.json` replacing `manifest.json`. The Core build embeds one ZIP and the app writes both variants. The Chromium public key fixes the ID at `fceglnhcpepcnbeoablfjffbgnfigjfj`. The browser test results are in [the receiver test notes](../tests/PsViethoa.FpkgBuilder.Tests/Browser/README.md).
