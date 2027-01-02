//! Khoá và chữ ký của gói giả. Mọi khoá ở đây là khoá công khai của gói giả mà LibOrbisPkg mang sẵn, không có khoá thật nào của Sony.

use num_bigint::BigUint;
use sha2::{Digest as _, Sha256};

use crate::{
    bytes::{put_be16, put_be32, put_be64},
    package::crypto::{Hash, cbc_encrypt, passcode_key},
    ps4::pkg::FAKE_KEYS,
};

/// Bảy modulus RSA-2048 của các khoá suy từ passcode, rồi modulus và số mũ bí mật của license debug.
static PUBLIC_KEYS: &[u8; 2304] = include_bytes!("../../../assets/ps4_public_keys.bin");
/// Khoá ký header của gói giả.
const SIGN_KEY: usize = 3;
const LICENSE_KEY: usize = 7;

pub(super) fn sha256(data: &[u8]) -> Hash {
    Sha256::digest(data).into()
}

fn modulus(index: usize) -> &'static [u8] {
    &PUBLIC_KEYS[index * 256..][..256]
}

fn power(value: &[u8], exponent: &BigUint, modulus: &[u8]) -> [u8; 256] {
    let raw = BigUint::from_bytes_be(value).modpow(exponent, &BigUint::from_bytes_be(modulus)).to_bytes_be();
    let mut out = [0; 256];
    out[256 - raw.len()..].copy_from_slice(&raw);
    out
}

/// Mã hoá 32 byte bằng khoá công khai. Phần đệm sinh từ chính khoá và dữ liệu nên kết quả luôn như nhau, đúng như chương trình của Sony.
fn encrypt(modulus: &[u8], data: &[u8; 32]) -> [u8; 256] {
    let seed = sha256(&sha256(&[modulus, data].concat()));
    let mut random = Twister::new(&std::array::from_fn(|i| u32::from_be_bytes([seed[4 * i], seed[4 * i + 1], seed[4 * i + 2], seed[4 * i + 3]])));
    let mut padded = [0u8; 256];
    padded[1] = 2;
    padded[224..].copy_from_slice(data);
    let mut at = 2;
    while at < 223 {
        let source: Vec<u8> = (0..12).flat_map(|_| random.next().to_be_bytes()).collect();
        for byte in sha256(&source).into_iter().filter(|b| *b != 0).take(223 - at) {
            padded[at] = byte;
            at += 1;
        }
    }
    power(&padded, &65537u32.into(), modulus)
}

/// Khoá ảnh PFS lưu trong gói, mở được bằng khoá chung của gói giả.
pub(super) fn image_key(key: &Hash) -> Vec<u8> {
    encrypt(&FAKE_KEYS[512..768], key).to_vec()
}

pub(super) fn header_signature(digest: &Hash) -> [u8; 256] {
    encrypt(modulus(SIGN_KEY), digest)
}

/// Mục `.entry_keys`: bảy khoá suy từ passcode, mỗi khoá một mã kiểm tra và một bản mã hoá.
pub(super) fn entry_keys(content_id: &str, passcode: &str) -> Vec<u8> {
    let mut id = [0u8; 48];
    id[..content_id.len()].copy_from_slice(content_id.as_bytes());
    let keys: [Hash; 7] = std::array::from_fn(|i| passcode_key(sha256, content_id, passcode, u32::try_from(i).unwrap_or(0)));
    let mut out = sha256(&id).to_vec();
    for key in &keys {
        out.extend(sha256(key).iter().zip(key).map(|(a, b)| a ^ b));
    }
    for (i, key) in keys.iter().enumerate() {
        // Khoá đầu chứa chính passcode.
        let plain = if i == 0 { passcode.as_bytes().try_into().unwrap_or(*key) } else { *key };
        out.extend(encrypt(modulus(i), &plain));
    }
    out
}

pub(super) const GAME: u32 = 0x1A;
pub(super) const DLC: u32 = 0x1B;
/// DLC chỉ mở quyền, không có dữ liệu.
pub(super) const DLC_NO_DATA: u32 = 0x1C;

/// `license.dat` của gói giả (chỉ base và DLC).
pub(super) fn license(content_id: &str, content_type: u32, entitlement_key: Option<&[u8; 16]>) -> Vec<u8> {
    let mut data = vec![0u8; 0x400];
    data[..4].copy_from_slice(b"RIF\0");
    put_be16(&mut data, 4, 1);
    put_be16(&mut data, 6, 0xFFFF);
    put_be64(&mut data, 0x10, 1_364_222_275);
    put_be64(&mut data, 0x18, i64::MAX.cast_unsigned());
    data[0x20..0x20 + content_id.len()].copy_from_slice(content_id.as_bytes());
    let id = sha256(&data[0x20..0x50]);
    put_be16(&mut data, 0x50, 0x200);
    put_be16(&mut data, 0x52, 0xF);
    put_be16(&mut data, 0x54, u16::try_from(content_type).unwrap_or(0));
    put_be16(&mut data, 0x56, if content_type == GAME { 3 } else { 0 });
    put_be32(&mut data, 0x58, u32::from(content_type == DLC_NO_DATA));
    put_be32(&mut data, 0x64, 1);
    data[0x260..0x270].copy_from_slice(&id[..16]);
    let mut secret = [0u8; 144];
    secret[..16].copy_from_slice(&id[16..]);
    if let Some(key) = entitlement_key {
        secret[0x70..0x80].copy_from_slice(key);
    }
    cbc_encrypt(&FAKE_KEYS[1024..], &id[..16], &mut secret);
    data[0x270..0x300].copy_from_slice(&secret);
    let signature = sign(&sha256(&data[..0x300]));
    data[0x300..].copy_from_slice(&signature);
    data
}

/// Chữ ký RSA-2048 PKCS#1 v1.5 với SHA-256 bằng khoá license debug.
fn sign(digest: &Hash) -> [u8; 256] {
    const PREFIX: [u8; 20] = [0, 0x30, 0x31, 0x30, 0x0D, 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x01, 0x05, 0x00, 0x04, 0x20];
    let mut padded = [0xFFu8; 256];
    (padded[0], padded[1]) = (0, 1);
    padded[204..224].copy_from_slice(&PREFIX);
    padded[224..].copy_from_slice(digest);
    power(&padded, &BigUint::from_bytes_be(modulus(LICENSE_KEY + 1)), modulus(LICENSE_KEY))
}

pub(super) fn license_info(content_id: &str, content_type: u32, entitlement_key: Option<&[u8; 16]>) -> Vec<u8> {
    let mut data = vec![0u8; 0x200];
    data[..content_id.len()].copy_from_slice(content_id.as_bytes());
    if let Some(key) = entitlement_key {
        data[0x30..0x40].copy_from_slice(key);
    }
    put_be32(&mut data, 0x40, u32::from(content_type == DLC_NO_DATA));
    put_be32(&mut data, 0x44, content_type);
    put_be32(&mut data, 0x4C, 1);
    data
}

/// Mersenne Twister MT19937, nạp bằng mảng.
struct Twister {
    state: [u32; 624],
    at: usize,
}

impl Twister {
    fn new(seed: &[u32; 8]) -> Self {
        let mut s = [0u32; 624];
        s[0] = 0x012B_D6AA;
        for i in 1..624 {
            s[i] = mix(s[i - 1]).wrapping_mul(0x6C07_8965).wrapping_add(u32::try_from(i).unwrap_or(0));
        }
        let mut at = 1;
        for (i, seed) in seed.iter().enumerate().cycle().take(624) {
            s[at] = (s[at] ^ mix(s[at - 1]).wrapping_mul(0x0019_660D)).wrapping_add(*seed).wrapping_add(u32::try_from(i).unwrap_or(0));
            at = advance(&mut s, at);
        }
        for _ in 0..623 {
            s[at] = (s[at] ^ mix(s[at - 1]).wrapping_mul(0x5D58_8B65)).wrapping_sub(u32::try_from(at).unwrap_or(0));
            at = advance(&mut s, at);
        }
        s[0] = 1 << 31;
        Self { state: s, at: 624 }
    }

    fn next(&mut self) -> u32 {
        if self.at == 624 {
            for i in 0..624 {
                let y = (self.state[i] & 0x8000_0000) | (self.state[(i + 1) % 624] & 0x7FFF_FFFF);
                self.state[i] = self.state[(i + 397) % 624] ^ (y >> 1) ^ if y & 1 == 1 { 0x9908_B0DF } else { 0 };
            }
            self.at = 0;
        }
        let mut y = self.state[self.at];
        self.at += 1;
        y ^= y >> 11;
        y ^= (y << 7) & 0x9D2C_5680;
        y ^= (y << 15) & 0xEFC6_0000;
        y ^ (y >> 18)
    }
}

fn mix(v: u32) -> u32 {
    v ^ (v >> 30)
}

fn advance(s: &mut [u32; 624], at: usize) -> usize {
    if at == 623 {
        s[0] = s[623];
        1
    } else {
        at + 1
    }
}
