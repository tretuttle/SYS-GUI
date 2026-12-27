use encoding_rs::UTF_16LE;

use crate::win32::{decode_bytes_with_codepage, decode_oem_bytes, is_dbcs_lead_byte, oem_codepage};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum DetectedEncoding {
    Undecided,
    Utf16Le,
    Utf8OrOem,
}

pub struct StreamDecoder {
    mode: DetectedEncoding,
    probe_buf: Vec<u8>,
    utf16_decoder: encoding_rs::Decoder,
    utf8_pending: Vec<u8>,
    oem_codepage_override: Option<u32>,
    finished: bool,
}

impl Default for StreamDecoder {
    fn default() -> Self {
        Self::new()
    }
}

impl StreamDecoder {
    pub fn new() -> Self {
        Self {
            mode: DetectedEncoding::Undecided,
            probe_buf: Vec::new(),
            utf16_decoder: UTF_16LE.new_decoder_without_bom_handling(),
            utf8_pending: Vec::new(),
            oem_codepage_override: None,
            finished: false,
        }
    }

    pub fn with_oem_codepage(cp: u32) -> Self {
        let mut s = Self::new();
        s.oem_codepage_override = Some(cp);
        s
    }

    fn effective_oem_codepage(&self) -> u32 {
        self.oem_codepage_override.unwrap_or_else(oem_codepage)
    }

    fn decode_oem(&self, bytes: &[u8]) -> String {
        match self.oem_codepage_override {
            Some(cp) => decode_bytes_with_codepage(bytes, cp),
            None => decode_oem_bytes(bytes),
        }
    }

    pub fn push(&mut self, chunk: &[u8]) -> String {
        if chunk.is_empty() || self.finished {
            return String::new();
        }
        match self.mode {
            DetectedEncoding::Undecided => {
                self.probe_buf.extend_from_slice(chunk);
                if self.probe_buf.len() >= 2 && self.probe_buf[0] == 0xFF && self.probe_buf[1] == 0xFE {
                    self.mode = DetectedEncoding::Utf16Le;
                    let rest = self.probe_buf.split_off(2);
                    self.probe_buf.clear();
                    return self.decode_utf16_chunk(&rest, false);
                }
                if self.probe_buf.len() >= 4 {
                    if looks_like_utf16_le(&self.probe_buf) {
                        self.mode = DetectedEncoding::Utf16Le;
                        let buf = std::mem::take(&mut self.probe_buf);
                        return self.decode_utf16_chunk(&buf, false);
                    } else {
                        self.mode = DetectedEncoding::Utf8OrOem;
                        let buf = std::mem::take(&mut self.probe_buf);
                        return self.decode_utf8_or_oem_chunk(&buf, false);
                    }
                }
                String::new()
            }
            DetectedEncoding::Utf16Le => self.decode_utf16_chunk(chunk, false),
            DetectedEncoding::Utf8OrOem => self.decode_utf8_or_oem_chunk(chunk, false),
        }
    }

    pub fn finish(&mut self) -> String {
        if self.finished {
            return String::new();
        }
        self.finished = true;
        match self.mode {
            DetectedEncoding::Undecided => {
                let buf = std::mem::take(&mut self.probe_buf);
                if buf.is_empty() {
                    return String::new();
                }
                if buf.len() >= 2 && buf[0] == 0xFF && buf[1] == 0xFE {
                    self.mode = DetectedEncoding::Utf16Le;
                    self.decode_utf16_chunk(&buf[2..], true)
                } else if buf.len() >= 2 && looks_like_utf16_le(&buf) {
                    self.mode = DetectedEncoding::Utf16Le;
                    self.decode_utf16_chunk(&buf, true)
                } else {
                    self.mode = DetectedEncoding::Utf8OrOem;
                    self.decode_utf8_or_oem_chunk(&buf, true)
                }
            }
            DetectedEncoding::Utf16Le => self.decode_utf16_chunk(&[], true),
            DetectedEncoding::Utf8OrOem => self.decode_utf8_or_oem_chunk(&[], true),
        }
    }

    fn decode_utf16_chunk(&mut self, chunk: &[u8], is_eof: bool) -> String {
        let cap = self
            .utf16_decoder
            .max_utf8_buffer_length(chunk.len())
            .unwrap_or(chunk.len().saturating_mul(3) + 16)
            .max(16);
        let mut out = String::with_capacity(cap);
        let (_res, _read, _had_errors) = self
            .utf16_decoder
            .decode_to_string(chunk, &mut out, is_eof);
        out
    }

    fn decode_utf8_or_oem_chunk(&mut self, chunk: &[u8], is_eof: bool) -> String {
        if !chunk.is_empty() {
            self.utf8_pending.extend_from_slice(chunk);
        }
        if self.utf8_pending.is_empty() {
            return String::new();
        }

        let mut out = String::new();
        let buf = std::mem::take(&mut self.utf8_pending);
        let mut pos = 0usize;

        while pos < buf.len() {
            match std::str::from_utf8(&buf[pos..]) {
                Ok(valid) => {
                    out.push_str(valid);
                    pos = buf.len();
                }
                Err(err) => {
                    let valid_len = err.valid_up_to();
                    if valid_len > 0 {
                        out.push_str(&String::from_utf8_lossy(&buf[pos..pos + valid_len]));
                        pos += valid_len;
                    }

                    match err.error_len() {
                        None if !is_eof => {
                            self.utf8_pending.extend_from_slice(&buf[pos..]);
                            break;
                        }
                        Some(_) | None => {
                            // Step through the contiguous OEM run by full DBCS character width
                            // (1 or 2 bytes via IsDBCSLeadByteEx) so we never test UTF-8 resumption
                            // in the middle of a 2-byte DBCS character (e.g. Shift-JIS 'です' or 'て表')
                            // and never split a complete 2-byte character at the end of a chunk.
                            let cp = self.effective_oem_codepage();
                            let mut end = pos;
                            let mut hold_trailing_lead = false;
                            while end < buf.len() {
                                let b = buf[end];
                                if end > pos
                                    && (b < 0x80
                                        || starts_valid_utf8_char(&buf[end..])
                                        || (!is_eof && is_incomplete_utf8_prefix(&buf[end..])))
                                {
                                    break;
                                }

                                if is_dbcs_lead_byte(cp, b) {
                                    if end + 1 < buf.len() {
                                        end += 2;
                                    } else if !is_eof {
                                        hold_trailing_lead = true;
                                        break;
                                    } else {
                                        end += 1;
                                    }
                                } else {
                                    end += 1;
                                }
                            }

                            if end > pos {
                                out.push_str(&self.decode_oem(&buf[pos..end]));
                            }
                            if hold_trailing_lead {
                                self.utf8_pending.extend_from_slice(&buf[end..]);
                                break;
                            }
                            pos = end;
                        }
                    }
                }
            }
        }

        out
    }
}

/// Detect UTF-16LE without BOM (used by Sysinternals psinfo.exe).
pub fn looks_like_utf16_le(bytes: &[u8]) -> bool {
    if bytes.len() >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE {
        return true;
    }
    if bytes.len() < 2 {
        return false;
    }
    let check_len = bytes.len().min(128) & !1;
    if check_len < 2 {
        return false;
    }
    let pairs = check_len / 2;
    let mut odd_nulls = 0usize;
    let mut even_non_nulls = 0usize;
    for i in 0..pairs {
        let lo = bytes[i * 2];
        let hi = bytes[i * 2 + 1];
        if hi == 0 {
            odd_nulls += 1;
        }
        if lo != 0 {
            even_non_nulls += 1;
        }
    }
    odd_nulls * 2 >= pairs && even_non_nulls * 2 >= pairs
}

fn starts_valid_utf8_char(slice: &[u8]) -> bool {
    match std::str::from_utf8(slice) {
        Ok(s) => !s.is_empty(),
        Err(e) => e.valid_up_to() > 0,
    }
}

fn is_incomplete_utf8_prefix(slice: &[u8]) -> bool {
    match std::str::from_utf8(slice) {
        Ok(_) => false,
        Err(e) => e.valid_up_to() == 0 && e.error_len().is_none(),
    }
}

pub fn decode_bytes(bytes: &[u8]) -> String {
    if !looks_like_utf16_le(bytes)
        && let Ok(text) = std::str::from_utf8(bytes)
    {
        return text.to_string();
    }
    let mut dec = StreamDecoder::new();
    let mut out = dec.push(bytes);
    out.push_str(&dec.finish());
    out
}

pub fn decode_bytes_with_oem_codepage(bytes: &[u8], cp: u32) -> String {
    let mut dec = StreamDecoder::with_oem_codepage(cp);
    let mut out = dec.push(bytes);
    out.push_str(&dec.finish());
    out
}
