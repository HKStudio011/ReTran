use std::{error::Error, fs, path::PathBuf};

use retran_hook::ring::FrameRing;

const NONCE: [u8; 16] = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
const GOLDEN_PIXELS: [u8; 16] = [
    255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255,
];

fn main() -> Result<(), Box<dyn Error>> {
    let mut ring = FrameRing::new(2, 2, 7, NONCE)?;
    assert_eq!(ring.publish(2, 2, 1_000, &[0; 16])?, Some(1));
    assert_eq!(ring.publish(2, 2, 2_000, &GOLDEN_PIXELS)?, Some(2));

    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../../ReTran.Tests/Hook/Fixtures/abi-v1-2x2.bin");
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::write(&path, ring.mapping_bytes())?;
    println!("wrote {}", path.display());
    Ok(())
}
