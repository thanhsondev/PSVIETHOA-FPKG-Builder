//! Vị trí các trường trên ổ (FreeBSD `struct fs`, `struct cg`, `struct ufs2_dinode`).

pub(super) const SUPERBLOCK: u64 = 65536;
pub(super) const MAGIC: u32 = 0x1954_0119;
pub(super) const CG_MAGIC: u32 = 0x0009_0255;
pub(super) const ROOT: u32 = 2;
pub(super) const INODE: usize = 256;
/// Số con trỏ khối nằm ngay trong inode; sau đó tới 3 tầng gián tiếp.
pub(super) const DIRECT: usize = 12;
pub(super) const DIR_CHUNK: usize = 512;
/// Khối của inode đếm theo đơn vị 512 byte.
pub(super) const SECTOR: u64 = 512;

pub(super) const TYPE_MASK: u16 = 0xF000;
pub(super) const TYPE_DIR: u16 = 0x4000;
pub(super) const TYPE_FILE: u16 = 0x8000;
pub(super) const TYPE_LINK: u16 = 0xA000;
pub(super) const DT_DIR: u8 = 4;
pub(super) const DT_FILE: u8 = 8;
pub(super) const DT_LINK: u8 = 10;

pub(super) const FLAG_SOFT_UPDATES: u32 = 0x02;
pub(super) const FLAG_GJOURNAL: u32 = 0x40;
pub(super) const FLAG_SU_JOURNAL: u32 = 0x800;

pub(super) mod sb {
    pub(crate) const SBLKNO: usize = 0x08;
    pub(crate) const CBLKNO: usize = 0x0c;
    pub(crate) const IBLKNO: usize = 0x10;
    pub(crate) const DBLKNO: usize = 0x14;
    pub(crate) const NCG: usize = 0x2c;
    pub(crate) const BSIZE: usize = 0x30;
    pub(crate) const FSIZE: usize = 0x34;
    pub(crate) const FRAG: usize = 0x38;
    pub(crate) const MINFREE: usize = 0x3c;
    pub(crate) const SBSIZE: usize = 0x68;
    pub(crate) const CSSIZE: usize = 0x9c;
    pub(crate) const CGSIZE: usize = 0xa0;
    pub(crate) const IPG: usize = 0xb8;
    pub(crate) const FPG: usize = 0xbc;
    pub(crate) const CLEAN: usize = 0xd1;
    pub(crate) const MOUNT: usize = 0xd4;
    pub(crate) const MOUNT_LEN: usize = 468;
    pub(crate) const TOTALS: usize = 0x3f0;
    pub(crate) const TIME: usize = 0x430;
    pub(crate) const SIZE: usize = 0x438;
    pub(crate) const DSIZE: usize = 0x440;
    pub(crate) const CSADDR: usize = 0x448;
    pub(crate) const PENDING_BLOCKS: usize = 0x450;
    pub(crate) const PENDING_INODES: usize = 0x458;
    pub(crate) const CHECK_HASH: usize = 0x51c;
    pub(crate) const FLAGS: usize = 0x520;
    pub(crate) const CONTIG: usize = 0x524;
    pub(crate) const MAGIC: usize = 0x55c;
    pub(crate) const MIN_LEN: usize = 0x560;
}

pub(super) mod cg {
    pub(crate) const MAGIC: usize = 0x04;
    pub(crate) const OLD_TIME: usize = 0x08;
    pub(crate) const INDEX: usize = 0x0c;
    pub(crate) const NDBLK: usize = 0x14;
    /// Bốn số 32 bit: thư mục, khối trống, inode trống, fragment trống.
    pub(crate) const COUNTS: usize = 0x18;
    pub(crate) const ROTOR: usize = 0x28;
    pub(crate) const FRAG_ROTOR: usize = 0x2c;
    pub(crate) const INODE_ROTOR: usize = 0x30;
    pub(crate) const INODES_USED: usize = 0x5c;
    pub(crate) const BLOCKS_FREE: usize = 0x60;
    pub(crate) const CLUSTER_SUMS: usize = 0x68;
    pub(crate) const CLUSTERS: usize = 0x6c;
    pub(crate) const NCLUSTERS: usize = 0x70;
    pub(crate) const NIBLK: usize = 0x74;
    pub(crate) const INODES_READY: usize = 0x78;
    pub(crate) const TIME: usize = 0x88;
    pub(crate) const MIN_LEN: usize = 0x90;
}

pub(super) use crate::bytes::{put_u16, put_u32, put_u64, u16_at, u32_at, u64_at};

pub(super) fn bit(map: &[u8], index: usize) -> bool {
    map[index / 8] & (1 << (index % 8)) != 0
}

pub(super) fn set_bit(map: &mut [u8], index: usize, on: bool) {
    let mask = 1 << (index % 8);
    if on { map[index / 8] |= mask } else { map[index / 8] &= !mask }
}

/// Chỗ một mục thư mục chiếm: 8 byte đầu, tên, byte 0, tròn 4.
pub(super) fn dir_entry_len(name: usize) -> usize {
    (8 + name + 1 + 3) & !3
}

#[derive(Debug, Clone)]
pub(super) struct Inode {
    pub(super) number: u32,
    pub(super) raw: Box<[u8; INODE]>,
}

impl Inode {
    pub(super) fn blank(number: u32) -> Self {
        Self { number, raw: Box::new([0; INODE]) }
    }

    pub(super) fn mode(&self) -> u16 {
        u16_at(&*self.raw, 0)
    }
    pub(super) fn set_mode(&mut self, v: u16) {
        put_u16(&mut *self.raw, 0, v);
    }
    pub(super) fn links(&self) -> u16 {
        u16_at(&*self.raw, 2)
    }
    pub(super) fn set_links(&mut self, v: u16) {
        put_u16(&mut *self.raw, 2, v);
    }
    /// uid rồi gid, 8 byte liền nhau.
    pub(super) fn copy_owner(&mut self, from: &Self) {
        self.raw[4..12].copy_from_slice(&from.raw[4..12]);
    }
    pub(super) fn size(&self) -> u64 {
        u64_at(&*self.raw, 16)
    }
    pub(super) fn set_size(&mut self, v: u64) {
        put_u64(&mut *self.raw, 16, v);
    }
    pub(super) fn sectors(&self) -> u64 {
        u64_at(&*self.raw, 24)
    }
    pub(super) fn set_sectors(&mut self, v: u64) {
        put_u64(&mut *self.raw, 24, v);
    }
    pub(super) fn modified(&self) -> i64 {
        u64_at(&*self.raw, 40).cast_signed()
    }
    pub(super) fn generation(&self) -> u32 {
        u32_at(&*self.raw, 80)
    }
    pub(super) fn set_generation(&mut self, v: u32) {
        put_u32(&mut *self.raw, 80, v);
    }
    /// 0-11 trực tiếp, 12-14 gián tiếp một, hai, ba tầng.
    pub(super) fn pointer(&self, i: usize) -> u64 {
        u64_at(&*self.raw, 112 + i * 8)
    }
    pub(super) fn set_pointer(&mut self, i: usize, v: u64) {
        put_u64(&mut *self.raw, 112 + i * 8, v);
    }
    pub(super) fn is_dir(&self) -> bool {
        self.mode() & TYPE_MASK == TYPE_DIR
    }
    pub(super) fn is_file(&self) -> bool {
        self.mode() & TYPE_MASK == TYPE_FILE
    }
    pub(super) fn is_link(&self) -> bool {
        self.mode() & TYPE_MASK == TYPE_LINK
    }
    /// Liên kết ngắn chứa đích ngay trong chỗ của các con trỏ.
    pub(super) fn inline_target(&self) -> Option<&[u8]> {
        let len = usize::try_from(self.size()).ok().filter(|n| *n < 120)?;
        (self.is_link() && self.sectors() == 0).then(|| &self.raw[112..112 + len])
    }
}
