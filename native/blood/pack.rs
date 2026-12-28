// Rust owns bounded pipe I/O. Only one input block is passed to Blood at a time.
use std::io::{self, Read, Write};
const BLOCK: usize = 1024 * 1024;
#[link(name = "checkpoint", kind = "static")]
unsafe extern "C" {
    fn fed_pack_v1(input: *const u8, len: usize, output: *mut u8, cap: usize) -> u64;
}

fn pack(mut input: impl Read, mut output: impl Write) -> io::Result<()> {
    let mut src = vec![0u8; BLOCK];
    let mut dst = vec![0u8; BLOCK + 65536];
    loop {
        let mut used = 0;
        while used < BLOCK {
            match input.read(&mut src[used..]) {
                Ok(0) => break,
                Ok(n) => used += n,
                Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
                Err(e) => return Err(e),
            }
        }
        if used == 0 { return output.flush(); }
        // SAFETY: live disjoint buffers, exact lengths and no retained pointers.
        let n = unsafe { fed_pack_v1(src.as_ptr(), used, dst.as_mut_ptr(), dst.len()) };
        if n == 0 || n > dst.len() as u64 {
            return Err(io::ErrorKind::InvalidData.into());
        }
        output.write_all(&dst[..n as usize])?;
    }
}

fn main() -> io::Result<()> {
    pack(io::stdin().lock(), io::stdout().lock())
}
