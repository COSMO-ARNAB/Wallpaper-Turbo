fn main() {
    let manifest = std::path::PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("../turbo-player/player.manifest");
    println!("cargo:rerun-if-changed=../turbo-player/player.manifest");
    println!("cargo:rustc-link-arg-bin=turbo-daemon=/MANIFEST:EMBED");
    println!(
        "cargo:rustc-link-arg-bin=turbo-daemon=/MANIFESTINPUT:{}",
        manifest.display()
    );
}
