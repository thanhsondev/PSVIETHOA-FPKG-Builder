//! Kết nối TCP có hạn chờ và huỷ được trong lúc đang đợi dữ liệu.

use std::{
    io::{self, Read as _, Write as _},
    net::{Shutdown, SocketAddr, TcpStream, ToSocketAddrs as _},
    time::{Duration, Instant},
};

use crate::{Error, Result, error::net, job::CancelToken};

/// Mỗi lần đợi mạng tối đa chừng này rồi xem có lệnh huỷ không.
const IDLE_POLL: Duration = Duration::from_millis(200);

pub(crate) struct Link {
    stream: TcpStream,
    peer: String,
    cancel: CancelToken,
}

impl Link {
    pub(crate) fn connect(host: &str, port: u16, timeout: Duration, cancel: &CancelToken) -> Result<Self> {
        cancel.check()?;
        let peer = format!("{host}:{port}");
        let failed = || format!("Không kết nối được {peer}");
        // PS5 chỉ nghe IPv4.
        let address: SocketAddr =
            (host, port).to_socket_addrs().map_err(net(failed()))?.find(SocketAddr::is_ipv4).ok_or_else(|| Error::invalid(format!("Địa chỉ không đúng: {host}")))?;
        let stream = TcpStream::connect_timeout(&address, timeout).map_err(net(failed()))?;
        stream.set_nodelay(true).and_then(|()| stream.set_read_timeout(Some(IDLE_POLL))).map_err(net(failed()))?;
        Ok(Self { stream, peer, cancel: cancel.clone() })
    }

    pub(crate) fn stream(&self) -> &TcpStream {
        &self.stream
    }

    /// Đọc những gì đang có. 0 = bên kia đóng. Lỗi nếu im lặng quá `idle`.
    pub(crate) fn read(&mut self, buf: &mut [u8], idle: Duration, mut waiting: impl FnMut()) -> Result<usize> {
        let since = Instant::now();
        loop {
            self.cancel.check()?;
            match self.stream.read(buf) {
                Err(e) if matches!(e.kind(), io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut | io::ErrorKind::Interrupted) => {
                    waiting();
                    if since.elapsed() >= idle {
                        let source = io::Error::new(io::ErrorKind::TimedOut, format!("không phản hồi sau {} giây", idle.as_secs()));
                        return Err(Error::Io { what: self.peer.clone(), source });
                    }
                }
                other => return other.map_err(net(self.peer.clone())),
            }
        }
    }

    pub(crate) fn write_all(&mut self, data: &[u8], idle: Duration) -> Result<()> {
        self.cancel.check()?;
        self.stream.set_write_timeout(Some(idle)).and_then(|()| self.stream.write_all(data)).map_err(net(self.peer.clone()))
    }

    /// Báo đã gửi xong, vẫn còn nhận được.
    pub(crate) fn finish_sending(&self) -> Result<()> {
        self.stream.shutdown(Shutdown::Write).map_err(net(self.peer.clone()))
    }
}
