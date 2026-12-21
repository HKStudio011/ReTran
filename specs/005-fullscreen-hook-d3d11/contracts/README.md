# Contracts: Exclusive Fullscreen Hook — D3D11 Vertical Slice

- [hook-ipc.md](hook-ipc.md): App ↔ Core inspection, consent, start, and fatal-reason contracts.
- [hook-abi.md](hook-abi.md): Rust ↔ Core control/frame shared-memory layout and state transitions.

These are version `1` contracts. Unit and integration tests must prove both sides reject unsupported versions and malformed lengths without accessing out-of-range memory. D3D12 must reuse these contracts unless a later versioned change is explicitly designed.
