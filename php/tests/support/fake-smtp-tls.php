<?php

/**
 * One-shot fake SMTP server speaking implicit TLS with a freshly generated SELF-SIGNED certificate.
 * Prints the port, then accepts exactly one connection; prints "HANDSHAKE_OK" / "HANDSHAKE_FAILED".
 */

declare(strict_types=1);

$key = openssl_pkey_new(['private_key_bits' => 2048, 'private_key_type' => OPENSSL_KEYTYPE_RSA]);
$csr = openssl_csr_new(['commonName' => 'localhost'], $key);
$crt = openssl_csr_sign($csr, null, $key, 1);
$pem = sys_get_temp_dir() . '/shape-tls-' . bin2hex(random_bytes(4)) . '.pem';
openssl_x509_export($crt, $c);
openssl_pkey_export($key, $k);
file_put_contents($pem, $c . $k);

$ctx = stream_context_create(['ssl' => ['local_cert' => $pem, 'verify_peer' => false]]);
$srv = stream_socket_server('ssl://127.0.0.1:0', $errno, $errstr, STREAM_SERVER_BIND | STREAM_SERVER_LISTEN, $ctx);
$name = stream_socket_get_name($srv, false);
fwrite(STDOUT, substr((string)strrchr((string)$name, ':'), 1) . "\n");
fflush(STDOUT);

$conn = @stream_socket_accept($srv, 10);
if ($conn === false) {
    fwrite(STDOUT, "HANDSHAKE_FAILED\n");
    @unlink($pem);
    exit(0);
}
fwrite(STDOUT, "HANDSHAKE_OK\n");
fwrite($conn, "220 fake\r\n");
while (($line = fgets($conn)) !== false) {
    $cmd = strtoupper(substr($line, 0, 4));
    fwrite($conn, match ($cmd) { 'EHLO' => "250 ok\r\n", 'MAIL', 'RCPT', 'RSET' => "250 ok\r\n", 'DATA' => "354 go\r\n", 'QUIT' => "221 bye\r\n", default => "250 ok\r\n" });
    if ($cmd === 'QUIT') {
        break;
    }
}
@unlink($pem);
