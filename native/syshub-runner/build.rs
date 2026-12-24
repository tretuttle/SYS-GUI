fn main() {
    println!("cargo:rerun-if-changed=resources/syshub.rc");
    println!("cargo:rerun-if-changed=resources/syshub.manifest");
    println!("cargo:rerun-if-changed=../../Assets/AppIcon.ico");
    println!("cargo:rerun-if-changed=assets/catalog.json");

    embed_resource::compile_for("resources/syshub.rc", ["SysHub"], embed_resource::NONE)
        .manifest_optional()
        .expect("Failed to compile Win32 resource script");
}
