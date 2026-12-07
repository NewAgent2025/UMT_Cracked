<?php
/**
 * Pure pass-through proxy
 * Only outputs what the remote URL returns — nothing else.
 */

$REMOTE = '/UMT_Cracked_Full/updateActivityLog.php';

$body = file_get_contents('php://input') ?: '';

$ch = curl_init($REMOTE);
curl_setopt_array($ch, [
    CURLOPT_POST           => true,
    CURLOPT_POSTFIELDS     => $body,
    CURLOPT_RETURNTRANSFER => true,
    CURLOPT_FOLLOWLOCATION => true,
    CURLOPT_TIMEOUT        => 60,
    CURLOPT_HEADER         => true,
    CURLOPT_HTTPHEADER     => [
        'Content-Type: application/octet-stream',
        'Content-Length: ' . strlen($body),
    ],
]);

$resp = curl_exec($ch);
$code = (int) curl_getinfo($ch, CURLINFO_HTTP_CODE);
$hs   = (int) curl_getinfo($ch, CURLINFO_HEADER_SIZE);
curl_close($ch);

if ($resp === false) {
    // Still pure — just die with no output if remote is unreachable
    exit;
}

// Status from remote only
http_response_code($code ?: 200);

// Forward only the headers the remote itself sent
$rawHeaders = substr($resp, 0, $hs);
foreach (explode("\r\n", $rawHeaders) as $h) {
    if ($h === '' || stripos($h, 'HTTP/') === 0) continue;
    // Skip hop-by-hop headers
    if (stripos($h, 'Transfer-Encoding:') === 0) continue;
    if (stripos($h, 'Connection:') === 0) continue;
    header($h, false);
}

// Body from remote only — nothing else
echo substr($resp, $hs);
exit;
