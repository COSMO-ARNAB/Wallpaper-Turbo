$ErrorActionPreference='Stop'
$repo = (Resolve-Path "$PSScriptRoot/..").Path
$source = "$repo/.codex-build/p5-glass"
if (!(Test-Path "$source/.git")) {
    git clone --depth 1 --branch v1.3.0 https://github.com/gelenmedya/rustyfiles.git $source
}
if ((git -C $source rev-parse HEAD) -ne 'e8df0b4388445d16aad6bc0143b88ce3465b6105') {throw 'Unexpected rf-glass revision'}
git -C $source diff --exit-code HEAD -- crates/rf-glass
if ($LASTEXITCODE) {throw 'Use unpatched GPU composition sources'}
$build = "$repo/.codex-build/p5-direct"
New-Item -ItemType Directory -Force "$build/src" | Out-Null
Copy-Item "$PSScriptRoot/glass.rs" "$build/src/lib.rs"
@'
[workspace]
[package]
name = "direct_glass"
version = "0.1.0"
edition = "2024"
[lib]
crate-type = ["cdylib"]
[dependencies]
rf-glass = { path = "../p5-glass/crates/rf-glass" }
[profile.release]
strip = "symbols"
'@ | Set-Content "$build/Cargo.toml"
Copy-Item "$PSScriptRoot/glass/Cargo.lock" "$build/Cargo.lock" -Force
cargo build --locked --manifest-path "$build/Cargo.toml" --release -j 2
if ($LASTEXITCODE) {throw 'Direct glass build failed'}
New-Item -ItemType Directory -Force "$PSScriptRoot/target/release" | Out-Null
Copy-Item "$build/target/release/direct_glass.dll","$repo/src/HyperGlass/rustyfiles-LICENSE.txt" "$PSScriptRoot/target/release"
