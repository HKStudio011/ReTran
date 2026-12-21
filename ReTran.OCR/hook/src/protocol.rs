//! Fixed-width little-endian ABI v1 types and validation for shared frame mappings.

use std::{error::Error, fmt, sync::atomic::AtomicU32};

/// Shared frame ABI version.
pub const ABI_VERSION: u32 = 1;
/// Largest accepted frame capacity width.
pub const MAX_FRAME_WIDTH: u32 = 3840;
/// Largest accepted frame capacity height.
pub const MAX_FRAME_HEIGHT: u32 = 2160;
/// Largest accepted complete frame mapping allocation.
pub const MAX_MAPPING_BYTES: u64 = 100_000_000;
/// Byte size of `FrameMapHeader`.
pub const FRAME_MAP_HEADER_BYTES: usize = 128;
/// Byte size of `FrameSlotHeader`.
pub const FRAME_SLOT_HEADER_BYTES: usize = 64;
/// Required number of frame slots.
pub const FRAME_SLOT_COUNT: usize = 3;
/// Wire format value for eight-bit BGRA pixels.
pub const BGRA8_FORMAT: u32 = 1;
/// Payload offset relative to each slot header.
pub const PAYLOAD_OFFSET: u64 = 64;

/// Errors detected before shared-memory data can be accepted or published.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ProtocolError {
    /// A checked ABI size or sequence calculation overflowed.
    ArithmeticOverflow,
    /// The owned mapping could not be allocated.
    AllocationFailed,
    /// The next sequence would wrap to the reserved value zero.
    SequenceExhausted,
    /// The published frame map cannot contain the geometry required by the control handshake.
    FrameMapCapacity,
    /// A mapping or frame field violated ABI v1.
    InvalidMetadata(&'static str),
    /// The supplied pixel slice does not match the checked frame payload size.
    PixelLengthMismatch { expected: usize, actual: usize },
}

impl fmt::Display for ProtocolError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::ArithmeticOverflow => formatter.write_str("checked ABI arithmetic overflowed"),
            Self::AllocationFailed => formatter.write_str("frame mapping allocation failed"),
            Self::SequenceExhausted => formatter.write_str("frame sequence is exhausted"),
            Self::FrameMapCapacity => {
                formatter.write_str("published frame map is smaller than the required geometry")
            }
            Self::InvalidMetadata(field) => write!(formatter, "invalid ABI metadata: {field}"),
            Self::PixelLengthMismatch { expected, actual } => write!(
                formatter,
                "pixel length mismatch: expected {expected} bytes, got {actual}"
            ),
        }
    }
}

impl Error for ProtocolError {}

/// Checked sizes derived from a frame mapping's capacity.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FrameMapLayout {
    /// Capacity width in pixels.
    pub width: u32,
    /// Capacity height in pixels.
    pub height: u32,
    /// Capacity row size in bytes.
    pub stride: u32,
    /// Aligned byte distance between consecutive slot headers.
    pub slot_stride_bytes: u64,
    /// Total frame mapping size in bytes.
    pub mapping_bytes: u64,
}

impl FrameMapLayout {
    /// Computes the exact ABI v1 layout for a nonzero BGRA8 capacity.
    ///
    /// # Errors
    ///
    /// Returns an error for zero or over-cap dimensions, a mapping larger than
    /// the allocation cap, or any overflow in layout arithmetic.
    pub fn new(width: u32, height: u32) -> Result<Self, ProtocolError> {
        if width == 0 || height == 0 || width > MAX_FRAME_WIDTH || height > MAX_FRAME_HEIGHT {
            return Err(ProtocolError::InvalidMetadata("dimensions"));
        }

        let stride = width
            .checked_mul(4)
            .ok_or(ProtocolError::ArithmeticOverflow)?;
        let payload_bytes = u64::from(stride)
            .checked_mul(u64::from(height))
            .ok_or(ProtocolError::ArithmeticOverflow)?;
        let unaligned_slot_stride = u64::from(FRAME_SLOT_HEADER_BYTES as u32)
            .checked_add(payload_bytes)
            .ok_or(ProtocolError::ArithmeticOverflow)?;
        let slot_stride_bytes = unaligned_slot_stride
            .checked_add(63)
            .map(|value| value & !63)
            .ok_or(ProtocolError::ArithmeticOverflow)?;
        let mapping_bytes = (FRAME_SLOT_COUNT as u64)
            .checked_mul(slot_stride_bytes)
            .and_then(|slots| slots.checked_add(FRAME_MAP_HEADER_BYTES as u64))
            .ok_or(ProtocolError::ArithmeticOverflow)?;
        if mapping_bytes > MAX_MAPPING_BYTES {
            return Err(ProtocolError::InvalidMetadata("mapping bytes"));
        }

        Ok(Self {
            width,
            height,
            stride,
            slot_stride_bytes,
            mapping_bytes,
        })
    }
}

#[repr(C)]
pub(crate) struct FrameMapHeader {
    magic: [u8; 8],
    abi_version: u32,
    header_bytes: u32,
    generation: u64,
    nonce: [u8; 16],
    width: u32,
    height: u32,
    stride: u32,
    format: u32,
    slot_count: u32,
    slot_header_bytes: u32,
    slot_stride_bytes: u64,
    mapping_bytes: u64,
    reserved: [u8; 48],
}

impl FrameMapHeader {
    pub(crate) fn new(layout: FrameMapLayout, generation: u64, nonce: [u8; 16]) -> Self {
        Self {
            magic: *b"RTHKFRM1",
            abi_version: ABI_VERSION,
            header_bytes: FRAME_MAP_HEADER_BYTES as u32,
            generation,
            nonce,
            width: layout.width,
            height: layout.height,
            stride: layout.stride,
            format: BGRA8_FORMAT,
            slot_count: FRAME_SLOT_COUNT as u32,
            slot_header_bytes: FRAME_SLOT_HEADER_BYTES as u32,
            slot_stride_bytes: layout.slot_stride_bytes,
            mapping_bytes: layout.mapping_bytes,
            reserved: [0; 48],
        }
    }
}

#[repr(C)]
pub(crate) struct FrameSlotHeader {
    pub(crate) sequence: u64,
    pub(crate) state: AtomicU32,
    pub(crate) format: u32,
    pub(crate) width: u32,
    pub(crate) height: u32,
    pub(crate) stride: u32,
    pub(crate) payload_bytes: u32,
    pub(crate) timestamp_qpc: i64,
    pub(crate) payload_offset: u64,
    pub(crate) reserved: [u8; 16],
}

impl FrameSlotHeader {
    pub(crate) fn free() -> Self {
        Self {
            sequence: 0,
            state: AtomicU32::new(0),
            format: 0,
            width: 0,
            height: 0,
            stride: 0,
            payload_bytes: 0,
            timestamp_qpc: 0,
            payload_offset: 0,
            reserved: [0; 16],
        }
    }
}

/// Checks native Rust sizes, alignments, and field offsets against ABI v1.
pub fn layout_matches_abi_v1() -> bool {
    use std::mem::{align_of, offset_of, size_of};

    size_of::<FrameMapHeader>() == FRAME_MAP_HEADER_BYTES
        && align_of::<FrameMapHeader>() == 8
        && offset_of!(FrameMapHeader, magic) == 0
        && offset_of!(FrameMapHeader, abi_version) == 8
        && offset_of!(FrameMapHeader, header_bytes) == 12
        && offset_of!(FrameMapHeader, generation) == 16
        && offset_of!(FrameMapHeader, nonce) == 24
        && offset_of!(FrameMapHeader, width) == 40
        && offset_of!(FrameMapHeader, height) == 44
        && offset_of!(FrameMapHeader, stride) == 48
        && offset_of!(FrameMapHeader, format) == 52
        && offset_of!(FrameMapHeader, slot_count) == 56
        && offset_of!(FrameMapHeader, slot_header_bytes) == 60
        && offset_of!(FrameMapHeader, slot_stride_bytes) == 64
        && offset_of!(FrameMapHeader, mapping_bytes) == 72
        && offset_of!(FrameMapHeader, reserved) == 80
        && size_of::<FrameSlotHeader>() == FRAME_SLOT_HEADER_BYTES
        && align_of::<FrameSlotHeader>() == 8
        && offset_of!(FrameSlotHeader, sequence) == 0
        && offset_of!(FrameSlotHeader, state) == 8
        && offset_of!(FrameSlotHeader, format) == 12
        && offset_of!(FrameSlotHeader, width) == 16
        && offset_of!(FrameSlotHeader, height) == 20
        && offset_of!(FrameSlotHeader, stride) == 24
        && offset_of!(FrameSlotHeader, payload_bytes) == 28
        && offset_of!(FrameSlotHeader, timestamp_qpc) == 32
        && offset_of!(FrameSlotHeader, payload_offset) == 40
        && offset_of!(FrameSlotHeader, reserved) == 48
}

/// Validates a complete frame-map header against the expected session identity.
///
/// Validation includes magic, version, sizes, generation, nonce, dimensions,
/// stride, format, slot geometry, mapping length, and zeroed reserved bytes.
///
/// # Errors
///
/// Returns an error when any field is invalid, arithmetic overflows, or the
/// actual byte slice length differs from `FrameMapHeader.MappingBytes`.
pub fn validate_frame_map(
    mapping: &[u8],
    expected_generation: u64,
    expected_nonce: &[u8; 16],
) -> Result<FrameMapLayout, ProtocolError> {
    let layout = read_frame_map_header(mapping, expected_generation, expected_nonce)?;
    if usize::try_from(layout.mapping_bytes).ok() != Some(mapping.len()) {
        return Err(ProtocolError::InvalidMetadata("mapping bytes"));
    }

    Ok(layout)
}

/// Validates the fixed 128-byte frame-map header without requiring the full mapping.
pub(crate) fn read_frame_map_header(
    mapping: &[u8],
    expected_generation: u64,
    expected_nonce: &[u8; 16],
) -> Result<FrameMapLayout, ProtocolError> {
    if mapping.len() < FRAME_MAP_HEADER_BYTES {
        return Err(ProtocolError::InvalidMetadata("mapping length"));
    }
    if &mapping[0..8] != b"RTHKFRM1" {
        return Err(ProtocolError::InvalidMetadata("magic"));
    }
    if u32_at(mapping, 8) != ABI_VERSION {
        return Err(ProtocolError::InvalidMetadata("ABI version"));
    }
    if u32_at(mapping, 12) != FRAME_MAP_HEADER_BYTES as u32 {
        return Err(ProtocolError::InvalidMetadata("header bytes"));
    }
    if u64_at(mapping, 16) != expected_generation {
        return Err(ProtocolError::InvalidMetadata("generation"));
    }
    if &mapping[24..40] != expected_nonce {
        return Err(ProtocolError::InvalidMetadata("nonce"));
    }

    let layout = FrameMapLayout::new(u32_at(mapping, 40), u32_at(mapping, 44))?;
    if u32_at(mapping, 48) != layout.stride {
        return Err(ProtocolError::InvalidMetadata("capacity stride"));
    }
    if u32_at(mapping, 52) != BGRA8_FORMAT {
        return Err(ProtocolError::InvalidMetadata("format"));
    }
    if u32_at(mapping, 56) != FRAME_SLOT_COUNT as u32 {
        return Err(ProtocolError::InvalidMetadata("slot count"));
    }
    if u32_at(mapping, 60) != FRAME_SLOT_HEADER_BYTES as u32 {
        return Err(ProtocolError::InvalidMetadata("slot header bytes"));
    }
    if u64_at(mapping, 64) != layout.slot_stride_bytes {
        return Err(ProtocolError::InvalidMetadata("slot stride"));
    }
    if u64_at(mapping, 72) != layout.mapping_bytes {
        return Err(ProtocolError::InvalidMetadata("mapping bytes"));
    }
    if mapping[80..128].iter().any(|byte| *byte != 0) {
        return Err(ProtocolError::InvalidMetadata("reserved bytes"));
    }

    Ok(layout)
}

pub(crate) struct FrameMetadata {
    pub stride: u32,
    pub payload_bytes: u32,
}

pub(crate) fn checked_frame_metadata(
    layout: &FrameMapLayout,
    width: u32,
    height: u32,
    pixel_len: usize,
) -> Result<FrameMetadata, ProtocolError> {
    if width == 0 || height == 0 || width > layout.width || height > layout.height {
        return Err(ProtocolError::InvalidMetadata("frame dimensions"));
    }

    let stride = width
        .checked_mul(4)
        .ok_or(ProtocolError::ArithmeticOverflow)?;
    let payload_bytes = stride
        .checked_mul(height)
        .ok_or(ProtocolError::ArithmeticOverflow)?;
    let expected = usize::try_from(payload_bytes).map_err(|_| ProtocolError::ArithmeticOverflow)?;
    if pixel_len != expected {
        return Err(ProtocolError::PixelLengthMismatch {
            expected,
            actual: pixel_len,
        });
    }

    Ok(FrameMetadata {
        stride,
        payload_bytes,
    })
}

fn u32_at(bytes: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
}

fn u64_at(bytes: &[u8], offset: usize) -> u64 {
    u64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{fs, path::Path};

    const GENERATION: u64 = 7;
    const NONCE: [u8; 16] = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    fn golden_vector() -> Vec<u8> {
        let path = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../ReTran.Tests/Hook/Fixtures/abi-v1-2x2.bin");
        fs::read(path).expect("golden ABI vector must exist")
    }

    fn u32_at(bytes: &[u8], offset: usize) -> u32 {
        u32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
    }

    fn u64_at(bytes: &[u8], offset: usize) -> u64 {
        u64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
    }

    #[test]
    fn layout_matches_abi_v1() {
        assert!(super::layout_matches_abi_v1());
    }

    #[test]
    fn resize_arithmetic_and_allocation_caps_are_checked() {
        let layout = FrameMapLayout::new(2, 2).unwrap();
        assert_eq!(layout.stride, 8);
        assert_eq!(layout.slot_stride_bytes, 128);
        assert_eq!(layout.mapping_bytes, 512);

        assert_eq!(
            FrameMapLayout::new(0, 2),
            Err(ProtocolError::InvalidMetadata("dimensions"))
        );
        for (width, height) in [(3841, 2160), (3840, 2161), (u32::MAX, u32::MAX)] {
            assert_eq!(
                FrameMapLayout::new(width, height),
                Err(ProtocolError::InvalidMetadata("dimensions"))
            );
        }

        let exact_4k = FrameMapLayout::new(3840, 2160).unwrap();
        assert_eq!(exact_4k.stride, 15_360);
        assert_eq!(exact_4k.slot_stride_bytes, 33_177_664);
        assert_eq!(exact_4k.mapping_bytes, 99_533_120);
    }

    #[test]
    fn over_total_mapping_bytes_is_rejected_from_header_only() {
        let mut bytes = golden_vector();
        bytes[72..80].copy_from_slice(&100_000_001_u64.to_le_bytes());
        assert!(validate_frame_map(&bytes, GENERATION, &NONCE).is_err());
    }

    #[test]
    fn golden_vector_matches_abi_v1_header() {
        let bytes = golden_vector();
        assert_eq!(bytes.len(), 512);
        assert_eq!(&bytes[0..8], b"RTHKFRM1");
        assert_eq!(u32_at(&bytes, 8), 1);
        assert_eq!(u32_at(&bytes, 12), 128);
        assert_eq!(u64_at(&bytes, 16), 7);
        assert_eq!(&bytes[24..40], &NONCE);
        assert_eq!(u32_at(&bytes, 40), 2);
        assert_eq!(u32_at(&bytes, 44), 2);
        assert_eq!(u32_at(&bytes, 48), 8);
        assert_eq!(u32_at(&bytes, 52), 1);
        assert_eq!(u32_at(&bytes, 56), 3);
        assert_eq!(u32_at(&bytes, 60), 64);
        assert_eq!(u64_at(&bytes, 64), 128);
        assert_eq!(u64_at(&bytes, 72), 512);
        assert!(bytes[80..128].iter().all(|byte| *byte == 0));

        let layout = validate_frame_map(&bytes, GENERATION, &NONCE).unwrap();
        assert_eq!(layout, FrameMapLayout::new(2, 2).unwrap());
    }

    #[test]
    fn validator_rejects_stale_and_invalid_metadata() {
        let bytes = golden_vector();

        let mut stale = bytes.clone();
        stale[16..24].copy_from_slice(&8_u64.to_le_bytes());
        assert!(validate_frame_map(&stale, GENERATION, &NONCE).is_err());
        assert!(validate_frame_map(&bytes, 8, &NONCE).is_err());

        let mut wrong_nonce = bytes.clone();
        wrong_nonce[24] ^= 1;
        assert!(validate_frame_map(&wrong_nonce, GENERATION, &NONCE).is_err());

        let mut zero_width = bytes.clone();
        zero_width[40..44].copy_from_slice(&0_u32.to_le_bytes());
        assert!(validate_frame_map(&zero_width, GENERATION, &NONCE).is_err());

        let mut wrong_stride = bytes.clone();
        wrong_stride[48..52].copy_from_slice(&12_u32.to_le_bytes());
        assert!(validate_frame_map(&wrong_stride, GENERATION, &NONCE).is_err());

        let mut nonzero_reserved = bytes.clone();
        nonzero_reserved[80] = 1;
        assert!(validate_frame_map(&nonzero_reserved, GENERATION, &NONCE).is_err());

        assert!(validate_frame_map(&bytes[..511], GENERATION, &NONCE).is_err());
    }
}
