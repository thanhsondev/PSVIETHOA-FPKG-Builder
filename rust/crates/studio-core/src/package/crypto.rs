//! Mật mã chung của gói PS4 và PS5: khoá sinh từ passcode, giải mã mục CNT, giải mã PFS.

use aes::{
    Aes128,
    cipher::{BlockDecrypt as _, BlockEncrypt as _, KeyInit as _, generic_array::GenericArray},
};

use sha2::{Digest as _, Sha256};

use crate::{Error, Result, bytes::be32_at};

pub(crate) type Hash = [u8; 32];

pub(crate) const XTS_SECTOR: usize = 0x1000;

pub(crate) fn check_passcode(passcode: &str) -> Result<()> {
    if passcode.len() == 32 && passcode.bytes().all(|b| matches!(b, b'!'..=b'~')) { Ok(()) } else { Err(Error::invalid("Passcode phải đúng 32 ký tự ASCII.")) }
}

/// Khoá thứ `index` của gói. Khoá 1 (EKPFS) mở lớp PFS, các khoá khác mở mục CNT.
pub(crate) fn passcode_key(hash: impl Fn(&[u8]) -> Hash, content_id: &str, passcode: &str, index: u32) -> Hash {
    let mut id = [0u8; 48];
    id.iter_mut().zip(content_id.bytes()).for_each(|(to, b)| *to = b);
    hash(&[&hash(&index.to_be_bytes())[..], &hash(&id), passcode.as_bytes()].concat())
}

/// Số thứ tự khoá của một mục CNT, lấy từ dòng 32 byte của nó trong bảng mục.
pub(crate) fn key_index(row: &[u8; 32]) -> u32 {
    (be32_at(row, 12) & 0xF000) >> 12
}

pub(crate) fn decrypt_entry(hash: impl Fn(&[u8]) -> Hash, row: &[u8; 32], key: &[u8], data: &mut [u8]) {
    let mut row = *row;
    row[24..].fill(0);
    let key = hash(&[&row[..], key].concat());
    cbc_decrypt(&key[16..], &key[..16], data);
}

pub(crate) fn cbc_decrypt(key: &[u8], iv: &[u8], data: &mut [u8]) {
    let cipher = Aes128::new(GenericArray::from_slice(key));
    let mut last = <[u8; 16]>::try_from(iv).unwrap_or_default();
    for block in data.as_chunks_mut::<16>().0 {
        let stored = *block;
        cipher.decrypt_block(GenericArray::from_mut_slice(block));
        block.iter_mut().zip(last).for_each(|(b, k)| *b ^= k);
        last = stored;
    }
}

pub(crate) fn cbc_encrypt(key: &[u8], iv: &[u8], data: &mut [u8]) {
    let cipher = Aes128::new(GenericArray::from_slice(key));
    let mut last = <[u8; 16]>::try_from(iv).unwrap_or_default();
    for block in data.as_chunks_mut::<16>().0 {
        block.iter_mut().zip(last).for_each(|(b, k)| *b ^= k);
        cipher.encrypt_block(GenericArray::from_mut_slice(block));
        last = *block;
    }
}

/// HMAC-SHA256 với khoá đã nạp sẵn, dùng lại cho nhiều đoạn dữ liệu. Khoá không dài quá 64 byte.
#[derive(Clone)]
pub(crate) struct Hmac {
    inner: Sha256,
    outer: Sha256,
}

impl Hmac {
    pub(crate) fn new(key: &[u8]) -> Self {
        let pad = |with: u8| -> [u8; 64] { std::array::from_fn(|i| key.get(i).copied().unwrap_or(0) ^ with) };
        Self { inner: Sha256::new_with_prefix(pad(0x36)), outer: Sha256::new_with_prefix(pad(0x5C)) }
    }

    pub(crate) fn sign(&self, data: &[u8]) -> Hash {
        self.outer.clone().chain_update(self.inner.clone().chain_update(data).finalize()).finalize().into()
    }
}

pub(crate) fn hmac(key: &[u8], data: &[u8]) -> Hash {
    Hmac::new(key).sign(data)
}

/// Khoá của lớp PFS ngoài. `new`: gói đời mới băm thêm một lượt với hạt giống trong superblock.
pub(crate) fn pfs_cipher(key: &Hash, seed: &[u8], new: bool) -> Xts {
    let key = if new { hmac(key, seed) } else { *key };
    let derived = hmac(&key, &[&1u32.to_le_bytes(), seed].concat());
    Xts::new(&derived[16..], &derived[..16])
}

/// AES-XTS với số sector là số little-endian, sector 4 KiB.
#[derive(Clone)]
pub(crate) struct Xts {
    data: Aes128,
    tweak: Aes128,
}

impl Xts {
    pub(crate) fn new(data: &[u8], tweak: &[u8]) -> Self {
        Self { data: Aes128::new(GenericArray::from_slice(data)), tweak: Aes128::new(GenericArray::from_slice(tweak)) }
    }

    /// `sector` dài bội số của 4 KiB: PS4 dùng đúng 4 KiB, lớp ngoài PS5 dùng 64 KiB.
    pub(crate) fn decrypt(&self, number: u64, sector: &mut [u8]) {
        self.run::<false>(number, sector);
    }

    pub(crate) fn encrypt(&self, number: u64, sector: &mut [u8]) {
        self.run::<true>(number, sector);
    }

    fn run<const ENCRYPT: bool>(&self, number: u64, sector: &mut [u8]) {
        let mut first = aes::Block::from(u128::from(number).to_le_bytes());
        self.tweak.encrypt_block(&mut first);
        let mut t = u128::from_le_bytes(first.into());
        for part in sector.as_chunks_mut::<XTS_SECTOR>().0 {
            t = self.part::<ENCRYPT>(t, part);
        }
    }

    /// Giải hoặc mã hoá 4 KiB với mặt nạ bắt đầu từ `t`; trả về mặt nạ của phần kế tiếp.
    fn part<const ENCRYPT: bool>(&self, mut t: u128, sector: &mut [u8; XTS_SECTOR]) -> u128 {
        let mut masks = [0u128; XTS_SECTOR / 16];
        for mask in &mut masks {
            *mask = t;
            t = (t << 1) ^ if t >> 127 == 1 { 0x87 } else { 0 };
        }
        let mask = |blocks: &mut [aes::Block]| {
            for (block, mask) in blocks.iter_mut().zip(&masks) {
                let v = u128::from_le_bytes((*block).into()) ^ mask;
                *block = v.to_le_bytes().into();
            }
        };
        let mut blocks = [aes::Block::default(); XTS_SECTOR / 16];
        blocks.iter_mut().zip(sector.as_chunks::<16>().0).for_each(|(to, from)| *to = (*from).into());
        mask(&mut blocks);
        if ENCRYPT {
            self.data.encrypt_blocks(&mut blocks);
        } else {
            self.data.decrypt_blocks(&mut blocks);
        }
        mask(&mut blocks);
        sector.as_chunks_mut::<16>().0.iter_mut().zip(&blocks).for_each(|(to, from)| *to = (*from).into());
        t
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cbc_matches_nist_sp800_38a() {
        let hex = |s: &str| -> Vec<u8> { (0..s.len()).step_by(2).map(|i| u8::from_str_radix(&s[i..i + 2], 16).expect("hex")).collect() };
        let mut data = hex("7649abac8119b246cee98e9b12e9197d5086cb9b507219ee95db113a917678b2");
        cbc_decrypt(&hex("2b7e151628aed2a6abf7158809cf4f3c"), &hex("000102030405060708090a0b0c0d0e0f"), &mut data);
        assert_eq!(data, hex("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51"));
        cbc_encrypt(&hex("2b7e151628aed2a6abf7158809cf4f3c"), &hex("000102030405060708090a0b0c0d0e0f"), &mut data);
        assert_eq!(data, hex("7649abac8119b246cee98e9b12e9197d5086cb9b507219ee95db113a917678b2"));
    }

    #[test]
    fn xts_matches_ieee_1619_vector_2() {
        // Bản rõ là các byte 0x44, số sector 0x3333333333: chỉ so khối đầu của sector.
        let mut sector = [0u8; XTS_SECTOR];
        sector[..16].copy_from_slice(&[0xC4, 0x54, 0x18, 0x5E, 0x6A, 0x16, 0x93, 0x6E, 0x39, 0x33, 0x40, 0x38, 0xAC, 0xEF, 0x83, 0x8B]);
        Xts::new(&[0x11; 16], &[0x22; 16]).decrypt(0x33_3333_3333, &mut sector);
        assert_eq!(sector[..16], [0x44; 16]);
        Xts::new(&[0x11; 16], &[0x22; 16]).encrypt(0x33_3333_3333, &mut sector);
        assert_eq!(sector[..4], [0xC4, 0x54, 0x18, 0x5E]);
    }

    #[test]
    fn hmac_matches_rfc_4231() {
        assert_eq!(crate::text::hex_lower(&hmac(b"Jefe", b"what do ya want for nothing?")), "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843");
    }
}
