//! Single-producer/single-consumer frame-ring publication over ABI v1 slots.

use std::{ptr, slice, sync::atomic::Ordering};

use crate::protocol::{
    BGRA8_FORMAT, FRAME_MAP_HEADER_BYTES, FRAME_SLOT_COUNT, FrameMapHeader, FrameMapLayout,
    FrameSlotHeader, PAYLOAD_OFFSET, ProtocolError, checked_frame_metadata,
};

const SLOT_FREE: u32 = 0;
const SLOT_WRITING: u32 = 1;
const SLOT_READY: u32 = 2;

/// An owned, naturally aligned ABI v1 mapping and its single producer state.
///
/// The consumer may live in another process. It claims `Ready` slots with an
/// acquire CAS and releases them to `Free`; this producer never reclaims any
/// other state.
pub struct FrameRing {
    storage: Vec<u64>,
    layout: FrameMapLayout,
    last_sequence: u64,
    last_timestamp_qpc: Option<i64>,
    dropped_capture_ticks: u64,
}

impl FrameRing {
    /// Allocates and initializes a mapping with all three slots in `Free`.
    ///
    /// # Errors
    ///
    /// Returns an error when dimensions or mapping arithmetic are invalid, the
    /// mapping cannot fit in memory, or allocation fails.
    pub fn new(
        width: u32,
        height: u32,
        generation: u64,
        nonce: [u8; 16],
    ) -> Result<Self, ProtocolError> {
        let layout = FrameMapLayout::new(width, height)?;
        let mapping_bytes =
            usize::try_from(layout.mapping_bytes).map_err(|_| ProtocolError::ArithmeticOverflow)?;
        let words = mapping_bytes
            .checked_div(size_of::<u64>())
            .filter(|_| mapping_bytes % size_of::<u64>() == 0)
            .ok_or(ProtocolError::ArithmeticOverflow)?;
        let mut storage = Vec::new();
        storage
            .try_reserve_exact(words)
            .map_err(|_| ProtocolError::AllocationFailed)?;
        storage.resize(words, 0);

        let mut ring = Self {
            storage,
            layout,
            last_sequence: 0,
            last_timestamp_qpc: None,
            dropped_capture_ticks: 0,
        };
        let header = FrameMapHeader::new(layout, generation, nonce);
        // SAFETY: Vec<u64> provides the required eight-byte alignment and the
        // allocation is at least as large as the complete header.
        unsafe {
            ring.storage
                .as_mut_ptr()
                .cast::<FrameMapHeader>()
                .write(header);
        }
        for slot_index in 0..FRAME_SLOT_COUNT {
            // SAFETY: new() checked every slot offset against the allocation;
            // each slot is eight-byte aligned and no slot aliases another.
            unsafe {
                ring.slot_header_ptr_mut(slot_index)
                    .write(FrameSlotHeader::free());
            }
        }
        Ok(ring)
    }

    /// Returns the exact little-endian bytes of the complete shared mapping.
    pub fn mapping_bytes(&self) -> &[u8] {
        // SAFETY: the allocation is initialized, contiguous, and remains alive
        // for the returned slice's lifetime. Its size was checked by new().
        unsafe {
            slice::from_raw_parts(
                self.storage.as_ptr().cast::<u8>(),
                self.storage.len() * size_of::<u64>(),
            )
        }
    }

    /// Publishes one BGRA8 frame using `Free → Writing → Ready` atomics.
    ///
    /// Returns `Ok(Some(sequence))` after release-publication, or `Ok(None)`
    /// when no slot is free and the capture tick is dropped. Sequence numbers
    /// start at one and are not consumed by a full-ring drop.
    ///
    /// # Errors
    ///
    /// Returns an error for invalid dimensions, timestamp, or pixel length,
    /// and when the next sequence would wrap to zero. Errors occur before a
    /// slot is claimed.
    pub fn publish(
        &mut self,
        width: u32,
        height: u32,
        timestamp_qpc: i64,
        pixels: &[u8],
    ) -> Result<Option<u64>, ProtocolError> {
        checked_frame_metadata(&self.layout, width, height, pixels.len())?;
        if timestamp_qpc < 0
            || self
                .last_timestamp_qpc
                .is_some_and(|previous| timestamp_qpc < previous)
        {
            return Err(ProtocolError::InvalidMetadata("timestamp"));
        }
        let sequence = self
            .last_sequence
            .checked_add(1)
            .filter(|sequence| *sequence != 0)
            .ok_or(ProtocolError::SequenceExhausted)?;

        let Some(slot_index) = self.claim_slot() else {
            self.dropped_capture_ticks = self.dropped_capture_ticks.saturating_add(1);
            return Ok(None);
        };
        self.write_claimed(slot_index, sequence, width, height, timestamp_qpc, pixels);
        Ok(Some(sequence))
    }

    /// Returns the number of capture ticks dropped because every slot was busy.
    pub fn dropped_capture_ticks(&self) -> u64 {
        self.dropped_capture_ticks
    }

    fn claim_slot(&mut self) -> Option<usize> {
        for slot_index in 0..FRAME_SLOT_COUNT {
            // SAFETY: slot_header_ptr always addresses a live AtomicU32 in this
            // mapping. Acquire pairs with the consumer's release-store to Free.
            let state = unsafe { &(*self.slot_header_ptr(slot_index)).state };
            if state
                .compare_exchange(
                    SLOT_FREE,
                    SLOT_WRITING,
                    Ordering::Acquire,
                    Ordering::Relaxed,
                )
                .is_ok()
            {
                return Some(slot_index);
            }
        }
        None
    }

    fn write_claimed(
        &mut self,
        slot_index: usize,
        sequence: u64,
        width: u32,
        height: u32,
        timestamp_qpc: i64,
        pixels: &[u8],
    ) {
        let metadata = checked_frame_metadata(&self.layout, width, height, pixels.len())
            .expect("the producer validates frame metadata before claiming a slot");
        debug_assert!(sequence > 0);
        debug_assert_eq!(self.last_sequence.checked_add(1), Some(sequence));

        let header = self.slot_header_ptr_mut(slot_index);
        // SAFETY: this producer exclusively owns a Writing slot. All metadata
        // and pixel writes precede the release-store to Ready. The destination
        // range was checked by FrameMapLayout and checked_frame_metadata.
        unsafe {
            ptr::addr_of_mut!((*header).sequence).write(sequence);
            ptr::addr_of_mut!((*header).format).write(BGRA8_FORMAT);
            ptr::addr_of_mut!((*header).width).write(width);
            ptr::addr_of_mut!((*header).height).write(height);
            ptr::addr_of_mut!((*header).stride).write(metadata.stride);
            ptr::addr_of_mut!((*header).payload_bytes).write(metadata.payload_bytes);
            ptr::addr_of_mut!((*header).timestamp_qpc).write(timestamp_qpc);
            ptr::addr_of_mut!((*header).payload_offset).write(PAYLOAD_OFFSET);
            ptr::copy_nonoverlapping(
                pixels.as_ptr(),
                header.cast::<u8>().add(PAYLOAD_OFFSET as usize),
                pixels.len(),
            );
            (*header).state.store(SLOT_READY, Ordering::Release);
        }
        self.last_sequence = sequence;
        self.last_timestamp_qpc = Some(timestamp_qpc);
    }

    fn slot_offset(&self, slot_index: usize) -> usize {
        debug_assert!(slot_index < FRAME_SLOT_COUNT);
        FRAME_MAP_HEADER_BYTES
            + slot_index * usize::try_from(self.layout.slot_stride_bytes).unwrap()
    }

    fn slot_header_ptr(&self, slot_index: usize) -> *const FrameSlotHeader {
        let offset = self.slot_offset(slot_index);
        // SAFETY: new() checked the total mapping size; u64 alignment satisfies
        // FrameSlotHeader's eight-byte alignment at every ABI slot offset.
        unsafe {
            self.storage
                .as_ptr()
                .cast::<u8>()
                .add(offset)
                .cast::<FrameSlotHeader>()
        }
    }

    fn slot_header_ptr_mut(&mut self, slot_index: usize) -> *mut FrameSlotHeader {
        let offset = self.slot_offset(slot_index);
        // SAFETY: new() checked the total mapping size; u64 alignment satisfies
        // FrameSlotHeader's eight-byte alignment at every ABI slot offset.
        unsafe {
            self.storage
                .as_mut_ptr()
                .cast::<u8>()
                .add(offset)
                .cast::<FrameSlotHeader>()
        }
    }

    #[cfg(test)]
    fn slot_state(&self, slot_index: usize) -> u32 {
        // SAFETY: the slot header is initialized and remains alive.
        unsafe {
            (*self.slot_header_ptr(slot_index))
                .state
                .load(Ordering::Acquire)
        }
    }

    #[cfg(test)]
    fn set_slot_state(&self, slot_index: usize, state: u32) {
        // SAFETY: tests use this only while no concurrent consumer is running.
        unsafe {
            (*self.slot_header_ptr(slot_index))
                .state
                .store(state, Ordering::Relaxed)
        }
    }

    #[cfg(test)]
    fn slot_sequence(&self, slot_index: usize) -> u64 {
        // SAFETY: tests read the sequence only outside concurrent publication.
        unsafe { (*self.slot_header_ptr(slot_index)).sequence }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{fs, path::Path};

    const FREE: u32 = 0;
    const WRITING: u32 = 1;
    const READY: u32 = 2;
    const READING: u32 = 3;
    const NONCE: [u8; 16] = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    const GOLDEN_PIXELS: [u8; 16] = [
        255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255,
    ];

    fn ring() -> FrameRing {
        FrameRing::new(2, 2, 7, NONCE).unwrap()
    }

    fn u64_at(bytes: &[u8], offset: usize) -> u64 {
        u64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
    }

    fn u32_at(bytes: &[u8], offset: usize) -> u32 {
        u32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
    }

    fn i64_at(bytes: &[u8], offset: usize) -> i64 {
        i64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
    }

    #[test]
    fn publishes_free_writing_ready_reading_free() {
        let mut ring = ring();
        assert_eq!(ring.slot_state(0), FREE);

        let slot = ring.claim_slot().unwrap();
        assert_eq!(slot, 0);
        assert_eq!(ring.slot_state(slot), WRITING);

        ring.write_claimed(slot, 1, 2, 2, 10, &GOLDEN_PIXELS);
        assert_eq!(ring.slot_state(slot), READY);
        assert_eq!(ring.slot_sequence(slot), 1);
        assert_eq!(&ring.mapping_bytes()[192..208], &GOLDEN_PIXELS);

        // SAFETY: the test has exclusive access to the ring and reads only its
        // atomic state while simulating the consumer side of the SPSC protocol.
        let state = unsafe { &(*ring.slot_header_ptr(slot)).state };
        assert_eq!(
            state.compare_exchange(READY, READING, Ordering::Acquire, Ordering::Relaxed),
            Ok(READY)
        );
        assert_eq!(ring.slot_state(slot), READING);
        state.store(FREE, Ordering::Release);
        assert_eq!(ring.slot_state(slot), FREE);

        assert_eq!(ring.publish(2, 2, 20, &GOLDEN_PIXELS).unwrap(), Some(2));
        assert_eq!(ring.slot_state(0), READY);
        assert_eq!(ring.slot_sequence(0), 2);
    }

    #[test]
    fn full_ring_drops_without_reclaiming_reading() {
        let mut ring = ring();
        ring.set_slot_state(0, READING);
        ring.set_slot_state(1, READY);
        ring.set_slot_state(2, READING);

        assert_eq!(ring.publish(2, 2, 10, &GOLDEN_PIXELS).unwrap(), None);
        assert_eq!(ring.dropped_capture_ticks(), 1);
        assert_eq!(ring.last_sequence, 0);
        assert_eq!(ring.slot_state(0), READING);
        assert_eq!(ring.slot_state(1), READY);
        assert_eq!(ring.slot_state(2), READING);
    }

    #[test]
    fn sequence_wrap_is_rejected() {
        let mut ring = ring();
        ring.last_sequence = u64::MAX;

        assert_eq!(
            ring.publish(2, 2, 10, &GOLDEN_PIXELS),
            Err(ProtocolError::SequenceExhausted)
        );
        assert_eq!(ring.dropped_capture_ticks(), 0);
        assert!((0..3).all(|index| ring.slot_state(index) == FREE));
    }

    #[test]
    fn invalid_frames_are_rejected_before_claiming() {
        let mut ring = ring();
        assert!(ring.publish(0, 2, 10, &GOLDEN_PIXELS).is_err());
        assert!(ring.publish(3, 2, 10, &[0; 24]).is_err());
        assert!(ring.publish(2, 2, 10, &[0; 15]).is_err());
        assert!((0..3).all(|index| ring.slot_state(index) == FREE));
        assert_eq!(ring.last_sequence, 0);
    }

    #[test]
    fn golden_vector_contains_known_slot_one_frame() {
        let path = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../ReTran.Tests/Hook/Fixtures/abi-v1-2x2.bin");
        let bytes = fs::read(path).expect("golden ABI vector must exist");

        assert_eq!(u64_at(&bytes, 128), 1);
        assert_eq!(u32_at(&bytes, 136), READY);
        assert_eq!(u64_at(&bytes, 256), 2);
        assert_eq!(u32_at(&bytes, 264), READY);
        assert_eq!(u32_at(&bytes, 268), 1);
        assert_eq!(u32_at(&bytes, 272), 2);
        assert_eq!(u32_at(&bytes, 276), 2);
        assert_eq!(u32_at(&bytes, 280), 8);
        assert_eq!(u32_at(&bytes, 284), 16);
        assert_eq!(i64_at(&bytes, 288), 2_000);
        assert_eq!(u64_at(&bytes, 296), 64);
        assert!(bytes[304..320].iter().all(|byte| *byte == 0));
        assert_eq!(&bytes[320..336], &GOLDEN_PIXELS);
        assert_eq!(u64_at(&bytes, 384), 0);
        assert_eq!(u32_at(&bytes, 392), FREE);
    }
}
