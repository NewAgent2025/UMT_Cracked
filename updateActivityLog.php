<?php
/*
 * updateActivityLog.php   — ConverterLogic Java chunk-viewer response generator
 * =============================================================================
 * REQUEST-DRIVEN and 1-to-1 with the world the client is viewing. The client's
 * request already contains every region's Anvil location table, in the client's
 * exact enumeration order, so the server builds the response straight from the
 * request — no server-side world folder needed, and nothing can drift out of
 * order no matter the OS/filesystem.
 *
 * -----------------------------------------------------------------------------
 * REQUEST (what the EXE sends to this endpoint) — gzip-compressed
 * -----------------------------------------------------------------------------
 *   gunzip(body) =
 *     lead(1) | sessionToken(36 ASCII) | opcode(1) | ...
 *   opcode 0x02 (handshake):  ... | regionCount(4, big-endian)
 *   opcode 0x03 (data):       ... | jobId(4) | field(4) | locationTable(1024*4) * N
 *     locationTable = a region's raw Anvil location table (1024 big-endian u32
 *       entries, entry = (sectorOffset<<8)|sectorCount; 0 = chunk absent), in the
 *       client's region order (verified: matches DIM-1, DIM1, overworld file order).
 *
 * RESPONSE
 *   V1 (answer to 0x02):  jobId(4) | handle(8) * N
 *   V2 (answer to 0x03):  ( handle(8) | record ) * N | FF*8 | trailer
 *   (then wrapped by umtEncrypt: gzip -> AES-256-CBC -> [ct][iv][terminator])
 *
 *   decoded_cell = cell - (x+1)*(z+1)*M_eff   (mod 2^32),  M_eff = jobId + handleHigh32
 *   decoded value == the chunk's raw location-table entry (0 = absent) -> 1-to-1.
 *   record form: full if the chosen (fewer) axis has >= 31 present lines, else compact.
 *     compact axis = fewer present lines (rows<=cols -> row, else column; tie -> row);
 *     one 128-byte trailer block per present line; entry[line] = M_eff + globalLine*0x80.
 *   jobId + handles are deterministic so the handshake and data responses agree.
 *
 * If a request ever arrives without usable table data, the server falls back to
 * reading $WORLD_DIR (same enumeration order), so it still works when tested by hand.
 * =============================================================================
 */

require_once __DIR__ . '/umtEncrypt.php';   // your crypto (umtEncrypt), unchanged

/* ============================== CONFIG ================================== */
$WORLD_DIR = __DIR__ . '/world';            // fallback only (used if request has no tables)
const JW_FULL_MIN_LINES = 31;               // chosen-axis lines >= 31 -> FULL record
const JW_SEED = 'ConverterLogic-JavaChunkViewer-v1';

/* ============================ 32-bit helpers =========================== */
function jw_u32(int $v): int { return $v & 0xFFFFFFFF; }
function jw_be(string $b, int $o): int {
    return ((ord($b[$o]) << 24) | (ord($b[$o+1]) << 16) | (ord($b[$o+2]) << 8) | ord($b[$o+3])) & 0xFFFFFFFF;
}
function jw_packN(int $v): string { return pack('N', $v & 0xFFFFFFFF); }
function jw_make_jobId(): string  { return substr(hash('sha256', JW_SEED . '|job', true), 0, 4); }
function jw_make_handle(int $i): string { return substr(hash('sha256', JW_SEED . '|h|' . $i, true), 0, 8); }

/* location table (1024 u32) -> ["x,z" => entry] for present (non-zero) chunks */
function jw_present_from_table(array $table): array
{
    $set = [];
    for ($i = 0; $i < 1024; $i++) {
        $e = $table[$i] & 0xFFFFFFFF;
        if ($e !== 0) { $x = $i % 32; $z = intdiv($i, 32); $set["$x,$z"] = $e; }
    }
    return $set;
}

function jw_axes(array $present): array
{
    $rows = []; $cols = [];
    foreach (array_keys($present) as $key) {
        [$x, $z] = explode(',', $key);
        $rows[(int)$z] = true; $cols[(int)$x] = true;
    }
    ksort($rows); ksort($cols);
    return [array_keys($rows), array_keys($cols)];
}

/* ============================ RECORD BUILDERS ========================== */
function jw_build_compact(int $M, array $present, int &$gk, string &$trailer): string
{
    [$rows, $cols] = jw_axes($present);
    $byCol = (count($rows) > count($cols));
    $lines = $byCol ? $cols : $rows;

    $word0 = 0;
    foreach ($lines as $L) $word0 |= (1 << $L);
    $word0 &= 0xFFFFFFFF;

    $entries = [];
    for ($i = 0; $i < 32; $i++) $entries[$i] = jw_be(random_bytes(4), 0);

    foreach ($lines as $L) {
        $entries[$L] = jw_u32($M + $gk * 0x80);
        $blk = '';
        for ($j = 0; $j < 32; $j++) {
            $x = $byCol ? $L : $j;
            $z = $byCol ? $j : $L;
            $val = $present["$x,$z"] ?? 0;
            $blk .= jw_packN(jw_u32($M * ($x + 1) * ($z + 1) + $val));
        }
        $trailer .= $blk;
        $gk++;
    }

    // flag: bit0=1 marks a COMPACT record (other bits unused by the client).
    $flag = (random_int(0, 255) | 0x01) & 0xFF;
    // b1 (second byte): the client reads bit0 of THIS byte to pick the decode
    // axis (b1&1==1 -> column-axis, ==0 -> row-axis; decompiled client 158511-158527).
    // It MUST match the axis this record was built along, or the client decodes
    // the region transposed (e.g. a 24x2 region renders as 2x24). Upper bits are
    // ignored by the client, so they stay random.
    $b1   = (random_int(0, 255) & 0xFE) | ($byCol ? 1 : 0);
    $body = chr($flag) . chr($b1) . jw_packN($word0);
    for ($i = 0; $i < 32; $i++) $body .= jw_packN($entries[$i]);
    return $body;              // 134 bytes
}

function jw_build_full(int $M, array $present): string
{
    $flag = random_int(0, 255) & 0xFC;              // bit0=0 full
    $body = chr($flag) . chr(random_int(0, 255));
    for ($idx = 0; $idx < 1024; $idx++) {
        $x = $idx % 32; $z = intdiv($idx, 32);
        $val = $present["$x,$z"] ?? 0;
        $body .= jw_packN(jw_u32($M * ($x + 1) * ($z + 1) + $val));
    }
    return $body;              // 4098 bytes
}

/* ============================ RESPONSE BUILDERS ======================== */
function jw_build_handshake(string $jobId, int $n): string
{
    $out = $jobId;
    for ($i = 0; $i < $n; $i++) $out .= jw_make_handle($i);
    return $out;
}

/* $tables = list of location tables (each 1024 u32), in the client's order. */
function jw_build_data(string $jobId, array $tables): string
{
    $jobBE = jw_be($jobId, 0);
    $records = ''; $trailer = ''; $gk = 0;
    foreach ($tables as $i => $table) {
        $handle  = jw_make_handle($i);
        $M       = jw_u32($jobBE + jw_be($handle, 4));
        $present = jw_present_from_table($table);
        [$rows, $cols] = jw_axes($present);
        $lines = min(count($rows), count($cols));
        if ($lines >= JW_FULL_MIN_LINES) {
            $body = jw_build_full($M, $present);
        } else {
            $body = jw_build_compact($M, $present, $gk, $trailer);
        }
        $records .= $handle . $body;
    }
    return $records . str_repeat("\xFF", 8) . $trailer;
}

/* ============================ REQUEST PARSING ========================== */
/* Returns [opcode|null, jobId(4)|null, tables[], count|null] from the request body.
 * The body is gzip-compressed; decompress first. Layout after gunzip:
 *   lead(1) token(36) opcode(1) ...   -> opcode at offset 37
 *   0x02: count(4 BE) at offset 38
 *   0x03: jobId(4) at 38, field(4) at 42, then 1024*4 tables from offset 46 */
function jw_parse_request(string $raw): array
{
    if (strlen($raw) >= 2 && substr($raw, 0, 2) === "\x1f\x8b") {   // gzip magic
        $dec = @gzdecode($raw);
        if ($dec !== false && $dec !== null) $raw = $dec;
    }
    $len = strlen($raw);
    if ($len < 38) return [null, null, [], null];
    $opcode = ord($raw[37]);
    if ($opcode === 0x02) {
        $count = ($len >= 42) ? jw_be($raw, 38) : null;
        return [0x02, null, [], $count];
    }
    if ($opcode === 0x03) {
        if ($len < 42) return [0x03, null, [], null];
        $jobId = substr($raw, 38, 4);
        // Tables come after jobId(4); there may be a 4-byte field before them. Auto-detect
        // the start so framing variations can't shift the tables (a shift = transposed regions).
        $start = null;
        foreach ([46, 42] as $cand) {                 // 46 = jobId+field, 42 = jobId only
            if (($len - $cand) % 4096 === 0 && ($len - $cand) > 0) { $start = $cand; break; }
        }
        if ($start === null) return [0x03, $jobId, [], 0];
        $tables = [];
        for ($o = $start; $o + 4096 <= $len; $o += 4096) {
            $t = [];
            for ($i = 0; $i < 1024; $i++) $t[$i] = jw_be($raw, $o + $i * 4);
            $tables[] = $t;
        }
        return [0x03, $jobId, $tables, count($tables)];
    }
    return [null, null, [], null];
}

/* Fallback: read the world folder in the same order the client enumerates
 * (full dimension-prefixed path sort), including chunkless files. */
function jw_folder_tables(string $worldDir): array
{
    $found = [];
    foreach (['', 'DIM-1/', 'DIM1/'] as $dim) {
        foreach (['entities', 'poi', 'region'] as $sub) {
            $p = $worldDir . '/' . $dim . $sub;
            if (is_dir($p)) {
                foreach (glob($p . '/*.mca') as $f) $found[$dim . $sub . '/' . basename($f)] = $f;
            }
        }
    }
    ksort($found, SORT_STRING);
    $tables = [];
    foreach ($found as $f) {
        if (!is_file($f) || filesize($f) <= 0) continue;
        $d = file_get_contents($f);
        if ($d === false || strlen($d) < 4096) continue;
        $t = [];
        for ($i = 0; $i < 1024; $i++) $t[$i] = jw_be($d, $i * 4);
        $tables[] = $t;
    }
    return $tables;
}

/* ===================== CONSOLE (Wii U / legacy edition) =============== *
 * The console client sends a request whose gunzipped body begins with lead
 * byte 0x00 (Java uses 0x01). Body layout:
 *   lead(1) | sessionToken(36) | region * N | pad(1)
 *   region = dim(1) | x(int32 BE) | z(int32 BE) | locationTable(1024*4)
 *   so each region block is 9 + 4096 = 4105 bytes; blocks start at offset 38.
 *   The 9-byte coord header gives the region's world (dim,x,z) -> the flag/key.
 *
 * The viewer decodes the response (reverse-engineered from the EXE's parser
 * FUN@0x4cbd.. and verified byte-exact on the 1-chunk capture, position-exact
 * on Dreamcraft) as a sequence of REGIONS laid back-to-back:
 *   region = flag(1) | handle(4) * 32 | row * 32
 *   row z  = cnt(1) | BM1(4) | BM5(4) | BM9(4) | BMd(4) | BM11(4)
 *            | extra(cnt) | cell(4) * popcount(BM5)
 *   - handle[z] is at  regionStart + 1 + z*4
 *   - column x present  <=>  bit x of BM5 ; the i-th present column's cell is
 *     cell[i], and the viewer recovers  sectorOffset = cell[i] - handle[z]
 *   - so  cell = handle[z] + sectorOffset   (sectorOffset = Anvil entry >> 8)
 *   - the client maps each region by its FLAG byte, which MUST equal the map
 *     key  x + 2*z + 3 (+4 for DIM-1, +8 for DIM1) of that region's coords.
 *   - BM9 is the per-row surface-colour field (real terrain data); BMd = BM5^BM9.
 *     Presence/positions do NOT depend on BM9, so we emit BM9 = BM5 (=> BMd = 0)
 *     as a uniform-colour placeholder, exactly as the Java path leaves colour a
 *     placeholder. Swap BM9 for real surface bytes to colour the top-down map.
 *
 * Each region's world coords (dim,x,z) travel in its 9-byte header, so the flag/
 * key is computed straight from the request with no extra input needed. Verified:
 * all 12 Dreamcraft region flags and the 1-chunk flag reproduce exactly. */

const JW_CON_BLOCK_START = 38;        // after lead(1)+token(36)+1
const JW_CON_BLOCK_SIZE  = 4105;      // 9-byte coord header + 4096-byte table

/* A Legacy Console Edition request (PS3 / Wii U / Xbox 360) is identified by its
 * STRUCTURE, not its lead byte — the lead byte varies (0x00 or 0x01) between builds,
 * and byte 37 is NOT a Java opcode (0x02/0x03). After lead(1)+token(36)+1 the body is
 * a whole number of 4105-byte region blocks (dim∈{0,1,2} + x(4) + z(4) + 4096 table).
 * This is specific enough that Java requests (opcode at byte 37; tables that make the
 * length NOT a multiple of 4105) and Bedrock (tiny LevelDB query) never match it. */
function jw_con_is_console(string $raw): bool {
    if (strlen($raw) >= 2 && substr($raw, 0, 2) === "\x1f\x8b") {
        $d = @gzdecode($raw); if ($d !== false && $d !== null) $raw = $d;
    }
    $len = strlen($raw);
    if ($len < JW_CON_BLOCK_START + 9 + 4096) return false;           // too short for one block
    if (in_array(ord($raw[37]), [0x02, 0x03], true)) return false;    // Java handshake / data
    $span = $len - JW_CON_BLOCK_START;
    $n    = intdiv($span, JW_CON_BLOCK_SIZE);
    if ($n < 1 || ($span - $n * JW_CON_BLOCK_SIZE) > 16) return false; // not whole 4105 blocks
    for ($k = 0; $k < $n; $k++) {                                     // every block starts on a valid dim
        $dim = ord($raw[JW_CON_BLOCK_START + $k * JW_CON_BLOCK_SIZE]);
        if ($dim !== 0 && $dim !== 1 && $dim !== 2) return false;
    }
    return true;
}

/* signed 32-bit big-endian read */
function jw_be_s(string $b, int $o): int {
    $v = jw_be($b, $o);
    return ($v >= 0x80000000) ? $v - 0x100000000 : $v;
}

/* -> list of regions, each ['dim'=>, 'x'=>, 'z'=>, 'present'=>["x,z"=>[offset,count]]] */
function jw_con_parse(string $raw): array {
    if (strlen($raw) >= 2 && substr($raw, 0, 2) === "\x1f\x8b") {
        $d = @gzdecode($raw); if ($d !== false && $d !== null) $raw = $d;
    }
    $len = strlen($raw);
    $regions = [];
    for ($b = JW_CON_BLOCK_START; $b + 9 + 4096 <= $len; $b += JW_CON_BLOCK_SIZE) {
        $dim = ord($raw[$b]);
        $x   = jw_be_s($raw, $b + 1);
        $z   = jw_be_s($raw, $b + 5);
        $tbl = $b + 9;
        $present = [];
        for ($i = 0; $i < 1024; $i++) {
            $e = jw_be($raw, $tbl + $i * 4);
            // store the sectorOffset (entry >> 8); this is what the viewer reconstructs
            // raw Anvil entry = (sectorOffset << 8) | sectorCount ; keep BOTH
            if ($e !== 0) $present[($i % 32) . ',' . intdiv($i, 32)] = [($e >> 8) & 0xFFFFFF, $e & 0xFF];
        }
        $regions[] = ['dim' => $dim, 'x' => $x, 'z' => $z, 'present' => $present];
    }
    return $regions;
}

/* deterministic per-region handles (values are irrelevant to the client as long
 * as cell - handle == sectorOffset, which we guarantee below) */
function jw_con_handles(int $regionIndex): array {
    $h = [];
    for ($z = 0; $z < 32; $z++) {
        $h[$z] = jw_be(substr(hash('sha256', JW_SEED . '|con|' . $regionIndex . '|' . $z, true), 0, 4), 0);
    }
    return $h;
}

function jw_con_flag(int $dim, int $x, int $z): int {
    $base = ($dim === 1) ? 4 : (($dim === 2) ? 8 : 0);     // overworld / DIM-1 / DIM1
    return ($base + $x + 2 * $z + 3) & 0xFF;
}

function jw_con_build_region(int $flag, array $present, array $handles): string {
    $out = chr($flag & 0xFF);
    for ($z = 0; $z < 32; $z++) $out .= jw_packN($handles[$z]);
    for ($z = 0; $z < 32; $z++) {
        $cols = [];
        for ($x = 0; $x < 32; $x++) if (isset($present["$x,$z"])) $cols[] = $x;
        if (!$cols) { $out .= str_repeat("\x00", 0x15); continue; }   // absent row
        /* BM5 = present columns. Each chunk's sector COUNT is encoded so the client
         * rebuilds the exact Anvil entry and reads the right bytes (a wrong count ->
         * corrupt chunk data -> holes / colour noise):
         *   count == 1 -> bit set in BM9
         *   count == 2 -> bit set in BMd
         *   otherwise  -> bit set in BM11 + the count appended as an extra byte
         *                 (extra bytes in ascending column order; cnt = popcount(BM11)). */
        $BM5 = $BM9 = $BMd = $BM11 = 0; $extra = '';
        foreach ($cols as $x) {
            $BM5 |= (1 << $x);
            $c = $present["$x,$z"][1] & 0xFF;
            if     ($c === 1) $BM9  |= (1 << $x);
            elseif ($c === 2) $BMd  |= (1 << $x);
            else            { $BM11 |= (1 << $x); $extra .= chr($c); }
        }
        $BM5 &= 0xFFFFFFFF; $BM9 &= 0xFFFFFFFF; $BMd &= 0xFFFFFFFF; $BM11 &= 0xFFFFFFFF;
        $out .= chr(strlen($extra))
              . jw_packN(0) . jw_packN($BM5) . jw_packN($BM9) . jw_packN($BMd) . jw_packN($BM11)
              . $extra;
        foreach ($cols as $x) {
            $off = $present["$x,$z"][0] & 0xFFFFFF;
            $out .= jw_packN(($handles[$z] + $off) & 0xFFFFFFFF);
        }
    }
    return $out;                                                    // 1 + 128 + rows
}

function jw_con_build(array $regions): string {
    $out = '';
    foreach ($regions as $k => $r) {
        $flag = jw_con_flag((int)$r['dim'], (int)$r['x'], (int)$r['z']);
        $out .= jw_con_build_region($flag, $r['present'], jw_con_handles($k));
    }
    return $out;
}

/* ================================ ENDPOINT ============================= */
function ual_fail(int $code, string $msg): void {
    http_response_code($code);
    header('Content-Type: text/plain; charset=utf-8');
    echo $msg;
    exit;
}

/* A BEDROCK request is a LevelDB sync query, NOT a chunk-map request. Its gzipped
 * body carries the literal marker "leveldb.BytewiseComparator" (Java and console
 * requests never do). The client applies the reply straight into the local LevelDB
 * VersionSet of the world it has open. If we answer it with Java/console chunk bytes
 * (which is what the folder fallback below would emit), those bytes get merged as a
 * VersionEdit whose log_number is smaller than the open DB's current log_number,
 * tripping the assertion at db\version_set.cc:829 ("edit->log_number_ >= log_number_")
 * and corrupting the save. Until the sync response can be reproduced byte-exact, we
 * must NOT emit world data here. Instead return a plain-JSON control reply: the client
 * routes any valid-JSON (i.e. non STREAM_ENDED) reply to its status branch, shows the
 * message, and NEVER touches LevelDB — so the world is left completely untouched. */
function jw_is_bedrock(string $raw): bool {
    if (strlen($raw) >= 2 && substr($raw, 0, 2) === "\x1f\x8b") {
        $d = @gzdecode($raw); if ($d !== false && $d !== null) $raw = $d;
    }
    return strpos($raw, 'leveldb.BytewiseComparator') !== false;
}

$raw = file_get_contents('php://input');
if ($raw === false) $raw = '';

/* ==========================================================================
 * BEDROCK (LevelDB) SYNC RESPONSE
 *
 * The Bedrock request is the world's own LevelDB manifest (a VersionEdit
 * stream: comparator + log/next-file/last-sequence + zero-or-more NewFile
 * records), prefixed by lead byte + 36-char session token + 0x01.
 *
 * The reply the original server sent is, exactly:
 *     id(32) | field0 u64=0 | fileCount u32 | per file:
 *             smallestLen u16 | largestLen u16 | number u64-BE |
 *             size u64-BE | level u8 | smallestKey | largestKey
 * i.e. the manifest's file list re-serialised in fixed width. This was
 * verified byte-for-byte against every official capture (0-file -> 44 bytes;
 * 1-file -> 102 bytes).
 *
 * The 32-byte id is fully derived from the reversed session token and the
 * manifest's current VersionEdit numbers (see jw_bedrock_build_id) — no table and
 * no per-token capture, so it is correct for any world and any fresh session token.
 * ====================================================================== */

/* 'ack'  : build and send the real sync reply (correct for every world & token).
 * 'safe' : reply with harmless JSON only (never renders, never touches the DB) —
 *          use it only if you deliberately want to open a world you know is
 *          already damaged without getting the crash dialog. */
define('JW_BEDROCK_MODE', 'ack');    // 'ack' | 'safe'

/* Subtract an unsigned integer from an 8-byte little-endian region with full
 * borrow propagation across all 8 bytes. $base is exactly 8 bytes (the minuend,
 * little-endian); the result is the 8-byte little-endian (base - $n) mod 2^64.
 * Done byte-by-byte so arbitrarily large manifest numbers (the converter routinely
 * emits log/next/sequence values near 2^64) never overflow PHP's signed int and the
 * borrow always reaches the high bytes. */
function jw_sub_le64(string $base, int $n): string {
    $out = $base; $borrow = 0;
    for ($i = 0; $i < 8; $i++) {
        $d = ($i < 8) ? (($n >> (8 * $i)) & 0xFF) : 0;   // byte i of the subtrahend
        $v = ord($base[$i]) - $d - $borrow;
        $borrow = ($v < 0) ? 1 : 0;
        $out[$i] = chr($v & 0xFF);
    }
    return $out;
}
/* Build the 32-byte response id for ANY session — fully deterministic, no table.
 *
 * The EXE forms the id from R = strrev(token): it takes R[4..36] (32 bytes) as four
 * consecutive 8-byte little-endian words and subtracts the manifest's current
 * VersionEdit numbers from three of them (the second word is copied unchanged):
 *
 *   id[ 0: 8] = LE64( R[28..36] ) - logNumber
 *   id[ 8:16] = R[20..28]                       (verbatim; its '-' bytes land at 10,15)
 *   id[16:24] = LE64( R[12..20] ) - nextFileNumber
 *   id[24:32] = LE64( R[ 4..12] ) - lastSequence
 *
 * Verified byte-exact against every official capture (tokens e10e96ab, 5f6aac82,
 * 56997af9, c29d1685, 0793fcc1, 4fdf4fd2). Because the token is a fresh random UUID
 * per run, only a derived formula like this is correct — a per-token table never is.
 * Full 8-byte borrow means it stays correct for the huge file numbers the converter
 * uses, where the old single-byte formula dropped the borrow into the next byte. */
function jw_bedrock_build_id(string $token, int $logNumber, int $nextFile, int $lastSeq): string {
    if (strlen($token) < 36) $token = str_pad($token, 36, '0');   // guard malformed token
    $R = strrev($token);
    return jw_sub_le64(substr($R, 28, 8), $logNumber)
         . substr($R, 20, 8)
         . jw_sub_le64(substr($R, 12, 8), $nextFile)
         . jw_sub_le64(substr($R,  4, 8), $lastSeq);
}
/* read a LEB128 varint at $o (advances $o). */
function jw_leb(string $b, int &$o): int {
    $r = 0; $s = 0;
    while ($o < strlen($b)) {
        $x = ord($b[$o]); $o++;
        $r |= ($x & 0x7f) << $s;
        if (($x & 0x80) === 0) break;
        $s += 7;
    }
    return $r;
}
/* Reassemble a LevelDB log file (the MANIFEST is one) into its logical records.
 * The log is a stream of 32768-byte blocks; each physical record is
 * crc(4) | length(2 LE) | type(1) | data and never crosses a block boundary —
 * when fewer than 7 bytes remain in a block they are zero padding and the next
 * record begins in the following block. A logical record is a single FULL(1)
 * record, or FIRST(2) + MIDDLE(3)* + LAST(4) fragments concatenated. Ignoring the
 * block padding and the fragment framing (treating every physical record as a
 * whole VersionEdit) silently corrupts everything past the first 32 KB — which is
 * how a LARGE world dropped files and lost chunks/regions in the viewer. */
function jw_leveldb_log_records(string $data): array {
    $BLOCK = 32768; $HDR = 7;
    $out = []; $frag = ''; $pos = 0; $n = strlen($data);
    while ($pos + $HDR <= $n) {
        $inBlock = $pos % $BLOCK;
        if ($BLOCK - $inBlock < $HDR) { $pos += ($BLOCK - $inBlock); continue; }  // skip trailing pad
        $len  = ord($data[$pos+4]) | (ord($data[$pos+5]) << 8);
        $type = ord($data[$pos+6]);
        $pos += $HDR;
        if ($pos + $len > $n) break;                                   // truncated tail
        $payload = substr($data, $pos, $len);
        $pos += $len;
        if     ($type === 1) { $out[] = $payload; $frag = ''; }        // FULL
        elseif ($type === 2) { $frag  = $payload; }                    // FIRST
        elseif ($type === 3) { $frag .= $payload; }                    // MIDDLE
        elseif ($type === 4) { $out[] = $frag . $payload; $frag = ''; } // LAST
        // type 0 (zero / padding) -> ignore
    }
    return $out;
}
/* Parse the request manifest -> ['token'=>, 'files'=>[[level,number,size,smallest,largest],...]] */
function jw_bedrock_parse(string $raw): ?array {
    if (strlen($raw) >= 2 && substr($raw, 0, 2) === "\x1f\x8b") {
        $d = @gzdecode($raw); if ($d !== false && $d !== null) $raw = $d;
    }
    if (strlen($raw) < 38) return null;
    $token    = substr($raw, 1, 36);
    $manifest = substr($raw, 38);              // after lead(1)+token(36)+0x01(1)
    $records  = jw_leveldb_log_records($manifest);
    /* A manifest is a SEQUENCE of VersionEdits spanning the DB's whole history.
     * The current version is obtained by applying them in order: kNewFile adds a
     * file, kDeletedFile removes one (by number), and the LAST kCompactPointer for
     * a level wins. Collecting kNewFile alone would resurrect files a later
     * kDeletedFile had removed, which is exactly how a compacted world ends up with
     * a wrong file list — so we track live files in a map keyed by file number. */
    $live    = [];   // file number => [level, number, size, smallest, largest]
    $seq     = [];   // file number => order-of-first-appearance (stable output order)
    $order   = 0;
    $cptrs   = [];   // EVERY compact pointer, in manifest order: [level, key]
    $logNo = 0; $nextFile = 0; $lastSeq = 0;   // latest VersionEdit numbers (for the id)
    foreach ($records as $p) {                 // each logical (reassembled) VersionEdit
        $j = 0;
        while ($j < strlen($p)) {
            $tag = ord($p[$j]); $j++;
            /* LevelDB VersionEdit tags (db/version_edit.cc):
             *   1 kComparator (len-prefixed string)       2 kLogNumber (varint)
             *   3 kNextFileNumber (varint)                4 kLastSequence (varint)
             *   5 kCompactPointer (level varint + key)    6 kDeletedFile (level + number)
             *   7 kNewFile (level + number + size + smallest + largest)
             *   9 kPrevLogNumber (varint)
             * Any tag can appear in any order; every one must be consumed exactly so a
             * later file is never dropped. An unknown tag can't be length-skipped, so
             * we stop that record but keep whatever was parsed before it. */
            if ($tag === 1) { $n = jw_leb($p, $j); $j += $n; }          // comparator
            elseif ($tag === 2) { $logNo    = jw_leb($p, $j); }         // log number
            elseif ($tag === 3) { $nextFile = jw_leb($p, $j); }         // next file number
            elseif ($tag === 4) { $lastSeq  = jw_leb($p, $j); }         // last sequence
            elseif ($tag === 9) { jw_leb($p, $j); }                     // prev log number
            elseif ($tag === 5) {                                       // compact pointer
                $cpLevel = jw_leb($p, $j);
                $n = jw_leb($p, $j); $cpKey = substr($p, $j, $n); $j += $n;
                /* The official reply echoes EVERY compact pointer the manifest
                 * recorded, in the exact order it recorded them (not one-per-level
                 * / latest-wins). Duplicate levels and even duplicate keys recur,
                 * so append each in order and never dedupe. */
                $cptrs[] = [$cpLevel, $cpKey];
            }
            elseif ($tag === 6) {                                       // deleted file
                jw_leb($p, $j); $num = jw_leb($p, $j);                 // level, number
                unset($live[$num]);                                   // remove from current version
            }
            elseif ($tag === 7) {                                       // new file
                $level = jw_leb($p, $j);
                $num   = jw_leb($p, $j);
                $size  = jw_leb($p, $j);
                $sn = jw_leb($p, $j); $sk = substr($p, $j, $sn); $j += $sn;
                $ln = jw_leb($p, $j); $lk = substr($p, $j, $ln); $j += $ln;
                if (!isset($seq[$num])) { $seq[$num] = $order++; }
                $live[$num] = [$level, $num, $size, $sk, $lk];
            } else { break; }                                          // unknown tag -> stop record
        }
    }
    $files = array_values($live);
    return ['token' => $token, 'files' => $files, 'cptrs' => $cptrs,
            'log' => $logNo, 'next' => $nextFile, 'seq' => $lastSeq];
}
/* 64-bit big-endian pack (works on 64-bit PHP). */
function jw_be64(int $v): string { return pack('J', $v); }
/* LevelDB InternalKeyComparator over two internal keys (user key + 8-byte
 * trailer). Files within a level must be ordered by this, ascending, or the
 * client trips db\version_set.cc:773 (overlapping/unsorted files in a level).
 * Order: user key bytewise ascending; ties broken by trailer DESCENDING
 * (higher sequence first). */
function jw_icmp_internal(string $a, string $b): int {
    $ua = substr($a, 0, -8); $ub = substr($b, 0, -8);
    $la = strlen($ua); $lb = strlen($ub); $m = min($la, $lb);
    for ($i = 0; $i < $m; $i++) {                 // unsigned bytewise memcmp
        $x = ord($ua[$i]); $y = ord($ub[$i]);
        if ($x !== $y) return ($x < $y) ? -1 : 1;
    }
    if ($la !== $lb) return ($la < $lb) ? -1 : 1;
    $ta = substr($a, -8); $tb = substr($b, -8);   // trailers (little-endian u64)
    for ($i = 7; $i >= 0; $i--) {                 // compare MSB-first, higher sorts first
        $x = ord($ta[$i]); $y = ord($tb[$i]);
        if ($x !== $y) return ($x > $y) ? -1 : 1;
    }
    return 0;
}
/* Build the full plaintext response for a parsed Bedrock request.
 *
 * Layout (verified byte-exact against every official capture):
 *   id(32)
 *   cpCount u32 | [ keyLen u16, level u8 ] * cpCount | key * cpCount   (compact ptrs)
 *   field0 u32 = 0
 *   fileCount u32
 *   [ smallestLen u16, largestLen u16 ] * N   (all files' length pairs)
 *   [ number u64-BE, size u64-BE, level u8 ] * N
 *   [ smallestKey, largestKey ] * N
 * Both the compact-pointer section and the file section use a SPLIT layout: all the
 * fixed-size headers first, then all the variable-length keys concatenated — never
 * interleaved per entry. (For 0 or 1 compact pointers the split and interleaved forms
 * are byte-identical, which is why earlier single-pointer captures still matched.)
 * Compact pointers keep their manifest order exactly (no sort, no dedupe). Files are
 * grouped by level ascending; WITHIN a level they follow LevelDB's own order — level 0
 * by file number ascending (level-0 files may overlap, so they're ordered by age, not
 * key), every deeper level by smallest internal key ascending. When there are no
 * compact pointers, cpCount(0)+field0(0) is the same 8 zero bytes earlier captures
 * showed. */
function jw_bedrock_build_response(array $req): string {
    $id    = jw_bedrock_build_id($req['token'], $req['log'] ?? 0, $req['next'] ?? 0, $req['seq'] ?? 0);
    $files = $req['files'];
    usort($files, function ($a, $b) {
        if ($a[0] !== $b[0]) return $a[0] <=> $b[0];   // level ascending
        if ($a[0] === 0) return $a[1] <=> $b[1];       // level 0: by file number ascending
        return jw_icmp_internal($a[3], $b[3]);         // deeper levels: by smallest key
    });
    $cptrs = $req['cptrs'] ?? [];                      // manifest order preserved

    $out  = pack('V', count($cptrs));                 // compact-pointer count u32
    foreach ($cptrs as $cp) {                         // headers: [keyLen u16, level u8]
        $out .= pack('v', strlen($cp[1])) . chr($cp[0] & 0xFF);
    }
    foreach ($cptrs as $cp) {                         // then all cp keys concatenated
        $out .= $cp[1];
    }
    $out .= pack('V', 0);                             // field0 u32 = 0
    $out .= pack('V', count($files));                 // fileCount u32
    foreach ($files as $f) {                          // group 1: length pairs
        $out .= pack('v', strlen($f[3])) . pack('v', strlen($f[4]));
    }
    foreach ($files as $f) {                          // group 2: number/size/level
        $out .= jw_be64($f[1]) . jw_be64($f[2]) . chr($f[0] & 0xFF);
    }
    foreach ($files as $f) {                          // group 3: keys
        $out .= $f[3] . $f[4];
    }
    return $id . $out;
}

/* BEDROCK guard — runs before every other dispatch so a LevelDB sync request
 * can never fall through to the chunk-map builders (whose chunk bytes, merged
 * into LevelDB, trip db\version_set.cc:829 and corrupt the save). */
if (jw_is_bedrock($raw)) {
    while (ob_get_level() > 0) ob_end_clean();

    if (JW_BEDROCK_MODE === 'ack') {
        $req = jw_bedrock_parse($raw);
        /* A world whose manifest reports a last-sequence above LevelDB's hard
         * ceiling (2^56-1 = kMaxSequenceNumber) is already corrupted on disk —
         * no reply can load it, and sending the normal binary reply makes the
         * client merge it and crash (db\dbformat.cc assertion). Fall through to
         * the safe JSON reply instead so the app shows an error rather than
         * crashing. Healthy worlds (seq below the ceiling) are unaffected. */
        $JW_KMAXSEQ = (1 << 56) - 1;
        if ($req !== null && (($req['seq'] ?? 0) < 0 || ($req['seq'] ?? 0) > $JW_KMAXSEQ)) {
            $req = null;                               // treat as unserviceable -> safe JSON below
        }
        if ($req !== null) {
            $plain = jw_bedrock_build_response($req);   // file list re-serialised + id
            try {
                $encrypted = umtEncrypt($plain);        // same transport as Java/console
            } catch (Throwable $e) {
                ual_fail(500, 'ERROR: bedrock response encryption failed: ' . $e->getMessage());
            }
            http_response_code(200);
            header('Content-Type: application/octet-stream');
            header('Content-Length: ' . strlen($encrypted));
            header('Cache-Control: no-store, no-cache, must-revalidate');
            header('Pragma: no-cache');
            header('Expires: 0');
            header('X-Content-Type-Options: nosniff');
            echo $encrypted;
            exit;
        }
    }

    /* 'safe' — valid JSON, so the client takes its status branch and never
     * touches LevelDB. No rendering, but no possibility of corruption. */
    http_response_code(200);
    header('Content-Type: application/json; charset=utf-8');
    header('Cache-Control: no-store, no-cache, must-revalidate');
    header('Pragma: no-cache');
    header('Expires: 0');
    $msg = 'Bedrock sync received.';
    echo json_encode([
        'status'  => false,
        'message' => $msg,
        'data'    => ['status' => false, 'message' => $msg],
    ]);
    exit;
}

/* CONSOLE path (Wii U / legacy edition): gunzipped body begins with lead 0x00.
 * Build the sector-location-map response straight from the request's tables. */
if (jw_con_is_console($raw)) {
    try {
        $regions = jw_con_parse($raw);
        if (!$regions) ual_fail(500, 'ERROR: console request carried no region tables');
        $plain = jw_con_build($regions);
        $encrypted = umtEncrypt($plain);          // constant token, exactly like the Java path
    } catch (Throwable $e) {
        ual_fail(500, 'ERROR: console build failed: ' . $e->getMessage());
    }
    while (ob_get_level() > 0) ob_end_clean();
    http_response_code(200);
    header('Content-Type: application/octet-stream');
    header('Content-Length: ' . strlen($encrypted));
    header('Cache-Control: no-store, no-cache, must-revalidate');
    header('Pragma: no-cache');
    header('Expires: 0');
    header('X-Content-Type-Options: nosniff');
    echo $encrypted;
    exit;
}

[$opcode, $reqJobId, $reqTables, $reqCount] = jw_parse_request($raw);

$jobId = (is_string($reqJobId) && strlen($reqJobId) === 4) ? $reqJobId : jw_make_jobId();

try {
    if ($opcode === 0x02) {
        /* HANDSHAKE: N is the region count the client sent. */
        $n = ($reqCount !== null && $reqCount > 0) ? $reqCount : count(jw_folder_tables($WORLD_DIR));
        if ($n <= 0) ual_fail(500, 'ERROR: handshake count is 0');
        $plain = jw_build_handshake($jobId, $n);
    } elseif ($opcode === 0x03) {
        /* DATA: build ONLY from the request's own location tables, in the client's exact
         * order. No folder fallback here — the folder's order can differ from the client's
         * (OS directory order), which is what makes regions land transposed/misplaced. If
         * the request somehow carried no tables, fail loudly instead of guessing. */
        if (!$reqTables) ual_fail(500, 'ERROR: data request carried no region tables');
        $plain = jw_build_data($jobId, $reqTables);
    } else {
        /* No recognizable request (e.g. manual browser hit): fall back to the folder so the
         * endpoint is still testable. Real client traffic always has an opcode. */
        $tables = jw_folder_tables($WORLD_DIR);
        if (!$tables) ual_fail(500, 'ERROR: no request opcode and no .mca under ' . $WORLD_DIR);
        // default to a handshake on an even counter, data on odd, just for manual testing
        $cf = __DIR__ . '/UpdateActivityCounter.txt';
        $c = is_file($cf) ? (int)@file_get_contents($cf) : 0;
        @file_put_contents($cf, (string)($c + 1), LOCK_EX);
        $plain = ($c % 2 === 0) ? jw_build_handshake($jobId, count($tables)) : jw_build_data($jobId, $tables);
    }
} catch (Throwable $e) {
    ual_fail(500, 'ERROR: build failed: ' . $e->getMessage());
}

try {
    $encrypted = umtEncrypt($plain);
} catch (Throwable $e) {
    ual_fail(500, 'ERROR: encryption failed: ' . $e->getMessage());
}

while (ob_get_level() > 0) ob_end_clean();
http_response_code(200);
header('Content-Type: application/octet-stream');
header('Content-Length: ' . strlen($encrypted));
header('Cache-Control: no-store, no-cache, must-revalidate');
header('Pragma: no-cache');
header('Expires: 0');
header('X-Content-Type-Options: nosniff');
echo $encrypted;
exit;
