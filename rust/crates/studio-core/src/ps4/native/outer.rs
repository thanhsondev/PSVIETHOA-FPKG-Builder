//! Khoá của PFS ngoài: mã hoá AES-XTS từng sector 4 KiB và ký HMAC-SHA256 từng khối 64 KiB. Khoá suy từ passcode của gói, như mọi gói giả.

use super::inner::BLOCK;
use crate::package::crypto::{Hash, Hmac, XTS_SECTOR, Xts, hmac, pfs_cipher};

const SECTORS: u64 = (BLOCK / XTS_SECTOR) as u64;

#[derive(Clone)]
pub(super) struct OuterKeys {
    pub seed: [u8; 16],
    cipher: Xts,
    sign: Hmac,
}

impl OuterKeys {
    /// `new`: SDK từ 5.00, khoá gốc đi qua thêm một lượt HMAC (cờ 0x2000000000000000 của header).
    pub(super) fn new(ekpfs: &Hash, seed: [u8; 16], new: bool) -> Self {
        let root = if new { hmac(ekpfs, &seed) } else { *ekpfs };
        let sign = Hmac::new(&hmac(&root, &[&2u32.to_le_bytes()[..], &seed].concat()));
        Self { seed, cipher: pfs_cipher(ekpfs, &seed, new), sign }
    }

    /// Mã hoá tại chỗ các khối 64 KiB liền nhau, `block` là số khối đầu tính từ đầu PFS.
    pub(super) fn encrypt(&self, block: u64, data: &mut [u8]) {
        for (number, sector) in (block * SECTORS..).zip(data.chunks_mut(XTS_SECTOR)) {
            self.cipher.encrypt(number, sector);
        }
    }

    pub(super) fn decrypt(&self, block: u64, data: &mut [u8]) {
        for (number, sector) in (block * SECTORS..).zip(data.chunks_mut(XTS_SECTOR)) {
            self.cipher.decrypt(number, sector);
        }
    }

    pub(super) fn sign(&self, data: &[u8]) -> Hash {
        self.sign.sign(data)
    }
}
