fn main() {
    println!("cargo:rustc-check-cfg=cfg(hustler_profile_train)");
    println!("cargo:rerun-if-env-changed=HUSTLER_PROFILE_TRAIN");
    if std::env::var("HUSTLER_PROFILE_TRAIN").as_deref() == Ok("1") {
        println!("cargo:rustc-cfg=hustler_profile_train");
    }
}
