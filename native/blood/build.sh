#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
out=../../artifacts/friends
mkdir -p "$out"
blood check
blood build checkpoint --release --opt 3 --lto full --emit staticlib --emit-header "$out/abi.h" -o "$out/libcheckpoint.a"
rustc --edition=2024 -O -C strip=symbols -C panic=abort -L "native=$out" pack.rs -o "$out/federation-pack"
cp "$(rustc --print sysroot)/share/doc/rust/COPYRIGHT-library.html" "$out/RUST-NOTICES.html.txt"
