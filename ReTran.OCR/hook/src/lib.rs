//! ReTran native hook support shared by the DLL, tests, and ABI vector generator.

// Keep the scaffolded Windows SDK dependency used by both crate types.
use windows as _;

pub mod protocol;
pub mod ring;
