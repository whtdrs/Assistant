#![deny(unsafe_op_in_unsafe_fn)]

mod keys;

use base64::{engine::general_purpose::STANDARD, Engine as _};
use chacha20poly1305::{
    aead::{Aead, KeyInit, Payload},
    ChaCha20Poly1305, Nonce,
};
use rsa::{pkcs8::DecodePrivateKey, traits::PublicKeyParts, Pkcs1v15Encrypt, RsaPrivateKey};
use std::{
    collections::HashMap,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr,
    slice,
    str,
    sync::{Arc, Mutex, OnceLock},
};
use zeroize::{Zeroize, Zeroizing};

const MAX_INPUT_BYTES: usize = 3 * 1024 * 1024;
const MAX_OUTPUT_BYTES: usize = 2 * 1024 * 1024;
const HAPP_PREFIX: &str = "happ://crypt5/";

static PRIVATE_KEYS: OnceLock<Mutex<HashMap<&'static str, Arc<RsaPrivateKey>>>> = OnceLock::new();

fn private_key(marker: &str) -> Result<Arc<RsaPrivateKey>, &'static str> {
    let (known_marker, encoded) = keys::CRYPT5_KEYS.iter()
        .find(|(candidate, _)| *candidate == marker)
        .copied()
        .ok_or("unknown crypt5 marker")?;

    let cache = PRIVATE_KEYS.get_or_init(|| Mutex::new(HashMap::new()));
    let mut guard = cache.lock().map_err(|_| "crypt5 key cache unavailable")?;
    if let Some(key) = guard.get(known_marker) {
        return Ok(Arc::clone(key));
    }

    let der = Zeroizing::new(STANDARD.decode(encoded).map_err(|_| "bundled crypt5 key data invalid")?);
    let parsed = RsaPrivateKey::from_pkcs8_der(&der).map_err(|_| "bundled crypt5 key invalid")?;
    let parsed = Arc::new(parsed);
    guard.insert(known_marker, Arc::clone(&parsed));
    Ok(parsed)
}

fn decode_b64_lenient(input: &str) -> Result<Vec<u8>, &'static str> {
    let mut normalized = String::with_capacity(input.len() + 3);
    for ch in input.chars() {
        if ch.is_ascii_whitespace() { continue; }
        match ch {
            '-' => normalized.push('+'),
            '_' => normalized.push('/'),
            'A'..='Z' | 'a'..='z' | '0'..='9' | '+' | '/' | '=' => normalized.push(ch),
            _ => {} // Match Android Base64.DEFAULT's lenient treatment of separators.
        }
    }
    let first_padding = normalized.find('=').unwrap_or(normalized.len());
    if normalized[first_padding..].bytes().any(|b| b != b'=') {
        return Err("invalid base64 padding");
    }
    normalized.truncate(first_padding);
    if normalized.len() % 4 == 1 { return Err("invalid base64 length"); }
    while normalized.len() % 4 != 0 { normalized.push('='); }
    STANDARD.decode(normalized).map_err(|_| "invalid base64")
}

fn swap_pairs(input: &[u8]) -> Vec<u8> {
    let mut output = input.to_vec();
    for pair in output.chunks_exact_mut(2) { pair.swap(0, 1); }
    output
}

fn block_pair_swap(input: &[u8]) -> Vec<u8> {
    let mut output = input.to_vec();
    for block in output.chunks_exact_mut(4) {
        block.swap(0, 2);
        block.swap(1, 3);
    }
    output
}

fn decrypt_body(body: &str, private_key: &RsaPrivateKey, salted: bool) -> Result<Vec<u8>, &'static str> {
    let bytes = body.as_bytes();
    if bytes.len() < 13 { return Err("crypt5 body too short"); }
    let nonce_bytes = &bytes[..12];
    let (salt, len_start): (Option<&[u8]>, usize) = if salted {
        if bytes.len() < 22 { return Err("crypt5 salted header too short"); }
        (Some(&bytes[14..22]), 22)
    } else {
        (None, 12)
    };

    let rest = &body[len_start..];
    let digit_count = rest.bytes().take_while(u8::is_ascii_digit).count();
    if digit_count == 0 { return Err("crypt5 segment length missing"); }
    let segment_len: usize = rest[..digit_count].parse().map_err(|_| "crypt5 segment length invalid")?;
    let packed = &rest[digit_count..];
    if packed.is_empty() || segment_len > packed.len().saturating_sub(1) {
        return Err("crypt5 segment truncated");
    }

    let url_b64 = &packed[1..1 + segment_len];
    let rsa_b64 = &packed[1 + segment_len..];
    let rsa_cipher = decode_b64_lenient(rsa_b64)?;
    if rsa_cipher.len() != private_key.size() { return Err("crypt5 RSA block length invalid"); }
    let mut rsa_plain = Zeroizing::new(
        private_key.decrypt(Pkcs1v15Encrypt, &rsa_cipher).map_err(|_| "crypt5 RSA decryption failed")?
    );
    if rsa_plain.iter().any(|b| !b.is_ascii()) { return Err("crypt5 wrapped key encoding invalid"); }
    rsa_plain = Zeroizing::new(swap_pairs(&rsa_plain));
    let rsa_value = Zeroizing::new(decode_b64_lenient(
        str::from_utf8(&rsa_plain).map_err(|_| "crypt5 wrapped key encoding invalid")?
    )?);
    if rsa_value.len() != 32 { return Err("crypt5 key length invalid"); }

    let mut chacha_key = Zeroizing::new(rsa_value.to_vec());
    if let Some(salt_bytes) = salt {
        for (index, byte) in chacha_key.iter_mut().enumerate() {
            *byte ^= salt_bytes[index % 8];
        }
    }

    let cipher_text = decode_b64_lenient(url_b64)?;
    let cipher = ChaCha20Poly1305::new_from_slice(&chacha_key).map_err(|_| "crypt5 key invalid")?;
    let intermediate = Zeroizing::new(
        cipher.decrypt(Nonce::from_slice(nonce_bytes), Payload { msg: &cipher_text, aad: &[] })
            .map_err(|_| "crypt5 authentication failed")?
    );
    if intermediate.iter().any(|b| !b.is_ascii()) { return Err("crypt5 payload encoding invalid"); }
    let final_b64 = Zeroizing::new(swap_pairs(&intermediate));
    let plaintext = decode_b64_lenient(
        str::from_utf8(&final_b64).map_err(|_| "crypt5 payload encoding invalid")?
    )?;
    if plaintext.len() > MAX_OUTPUT_BYTES { return Err("crypt5 output exceeds limit"); }
    str::from_utf8(&plaintext).map_err(|_| "crypt5 plaintext is not UTF-8")?;
    Ok(plaintext)
}

fn decrypt_crypt5(link: &str) -> Result<Vec<u8>, &'static str> {
    if link.len() > MAX_INPUT_BYTES { return Err("input exceeds limit"); }
    let trimmed = link.trim();
    let payload = trimmed.get(HAPP_PREFIX.len()..)
        .filter(|_| trimmed.get(..HAPP_PREFIX.len()).is_some_and(|p| p.eq_ignore_ascii_case(HAPP_PREFIX)))
        .ok_or("not a Happ crypt5 link")?;
    if payload.is_empty() { return Err("crypt5 payload is empty"); }
    if !payload.is_ascii() { return Err("crypt5 payload must be ASCII"); }

    let shuffled = block_pair_swap(payload.as_bytes());
    if shuffled.len() < 8 { return Err("crypt5 payload too short"); }
    let marker_bytes = [&shuffled[..4], &shuffled[shuffled.len()-4..]].concat();
    let marker = str::from_utf8(&marker_bytes).map_err(|_| "crypt5 marker invalid")?;
    let body_bytes = &shuffled[4..shuffled.len()-4];
    let body = str::from_utf8(body_bytes).map_err(|_| "crypt5 body invalid")?;
    if body.len() < 13 { return Err("crypt5 body too short"); }

    let private_key = private_key(marker)?;

    let prefer_salted = !body.as_bytes()[12].is_ascii_digit();
    match decrypt_body(body, private_key.as_ref(), prefer_salted) {
        Ok(value) => Ok(value),
        Err(_) => decrypt_body(body, private_key.as_ref(), !prefer_salted),
    }
}

#[no_mangle]
pub unsafe extern "C" fn assistant_happ_crypt5_decrypt(
    input_ptr: *const u8,
    input_len: usize,
    output_ptr: *mut *mut u8,
    output_len: *mut usize,
) -> i32 {
    if input_ptr.is_null() || output_ptr.is_null() || output_len.is_null() || input_len == 0 || input_len > MAX_INPUT_BYTES {
        return -1;
    }
    unsafe { *output_ptr = ptr::null_mut(); *output_len = 0; }
    let result = catch_unwind(AssertUnwindSafe(|| {
        let input = unsafe { slice::from_raw_parts(input_ptr, input_len) };
        let link = str::from_utf8(input).map_err(|_| "input is not UTF-8")?;
        decrypt_crypt5(link)
    }));
    match result {
        Ok(Ok(mut plaintext)) => {
            if plaintext.is_empty() || plaintext.len() > MAX_OUTPUT_BYTES {
                plaintext.zeroize();
                return -2;
            }
            let boxed = plaintext.into_boxed_slice();
            let len = boxed.len();
            let raw = Box::into_raw(boxed) as *mut u8;
            unsafe { *output_ptr = raw; *output_len = len; }
            0
        }
        _ => -2,
    }
}

#[no_mangle]
pub unsafe extern "C" fn assistant_happ_free(buffer: *mut u8, length: usize) {
    if buffer.is_null() { return; }
    let slice_ptr = ptr::slice_from_raw_parts_mut(buffer, length);
    let mut boxed = unsafe { Box::from_raw(slice_ptr) };
    boxed.zeroize();
}

#[cfg(test)]
mod tests {
    use super::*;
    use rand::rngs::OsRng;
    use rsa::{traits::PublicKeyParts, Pkcs1v15Encrypt, RsaPublicKey};
    use chacha20poly1305::aead::{Aead, KeyInit, Payload};

    fn test_link(marker: &str, salted: bool, tag: &str) -> (String, String) {
        let private = private_key(marker).unwrap();
        let public = RsaPublicKey::from(private.as_ref());
        let url = "https://sub.example.test/profile?token=synthetic-fixture";
        let wrapped = [0x42u8; 32];
        let salt = b"s4ltS4Lt";
        let mut chacha_key = wrapped;
        if salted {
            for i in 0..32 { chacha_key[i] ^= salt[i % 8]; }
        }
        let nonce = b"n0nce-12char";
        let inner = swap_pairs(STANDARD.encode(url.as_bytes()).as_bytes());
        let chacha = ChaCha20Poly1305::new_from_slice(&chacha_key).unwrap();
        let sealed = chacha.encrypt(Nonce::from_slice(nonce), Payload { msg: &inner, aad: &[] }).unwrap();
        let segment = STANDARD.encode(sealed);
        let wrapped_text = swap_pairs(STANDARD.encode(wrapped).as_bytes());
        let rsa_cipher = public.encrypt(&mut OsRng, Pkcs1v15Encrypt, &wrapped_text).unwrap();
        let rsa_b64 = STANDARD.encode(rsa_cipher);
        let body = format!(
            "{}{}{}{}x{}{}",
            std::str::from_utf8(nonce).unwrap(),
            if salted { tag } else { "" },
            if salted { std::str::from_utf8(salt).unwrap() } else { "" },
            segment.len(), segment, rsa_b64
        );
        let marker_full = format!("{}{}{}", &marker[..4], body, &marker[4..]);
        let payload = block_pair_swap(marker_full.as_bytes());
        (format!("{}{}", HAPP_PREFIX, std::str::from_utf8(&payload).unwrap()), url.to_string())
    }

    #[test]
    fn decrypts_salted_and_legacy_links_for_multiple_markers() {
        let all = keys::CRYPT5_KEYS;
        assert!(all.len() >= 3);
        for marker in [all[0].0, all[all.len()/2].0, all[all.len()-1].0] {
            for salted in [false, true] {
                let (link, expected) = test_link(marker, salted, "tg");
                assert_eq!(decrypt_crypt5(&link).unwrap(), expected.as_bytes());
            }
        }
    }

    #[test]
    fn retries_salted_layout_when_the_tag_starts_with_a_digit() {
        let marker = keys::CRYPT5_KEYS[0].0;
        let (link, expected) = test_link(marker, true, "7g");
        assert_eq!(decrypt_crypt5(&link).unwrap(), expected.as_bytes());
    }

    #[test]
    fn rejects_unknown_markers_tampering_and_oversized_input() {
        assert!(decrypt_crypt5("happ://crypt5/not-a-real-payload").is_err());
        let (mut link, _) = test_link(keys::CRYPT5_KEYS[0].0, true, "tg");
        let index = link.len() / 2;
        link.replace_range(index..index+1, if &link[index..index+1] == "A" { "B" } else { "A" });
        assert!(decrypt_crypt5(&link).is_err());
        assert!(decrypt_crypt5(&format!("{}{}", HAPP_PREFIX, "A".repeat(MAX_INPUT_BYTES))).is_err());
    }
}
