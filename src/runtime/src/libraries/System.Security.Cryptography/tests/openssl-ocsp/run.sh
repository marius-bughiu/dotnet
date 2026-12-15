#!/usr/bin/env bash
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
set -euo pipefail

source_dir=$(cd "$(dirname "$0")" && pwd)
objects=$(cd "$1" && pwd)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
cd "$fixture"
umask 077

# Generate one ordinary, issuer-signed GOOD response for all return-code cases.
openssl req -x509 -newkey rsa:2048 -nodes -days 3 -subj '/CN=OCSP test CA' \
    -keyout ca.key -out ca.pem -addext 'basicConstraints=critical,CA:TRUE' \
    -addext 'keyUsage=critical,keyCertSign,cRLSign,digitalSignature' 2>ca.log || {
    cat ca.log >&2
    exit 1
}
openssl req -new -newkey rsa:2048 -nodes -subj '/CN=leaf' -keyout leaf.key -out leaf.csr 2>leaf.log || {
    cat leaf.log >&2
    exit 1
}
openssl x509 -req -in leaf.csr -CA ca.pem -CAkey ca.key -set_serial 2 -days 2 -out leaf.pem
printf 'V\t%s\t\t02\tunknown\t/CN=leaf\n' "$(date -u -d '+2 days' +%y%m%d%H%M%SZ)" >index
openssl ocsp -index index -rsigner ca.pem -rkey ca.key -CA ca.pem -issuer ca.pem -cert leaf.pem \
    -ndays 1 -respout response.der
openssl ocsp -respin response.der -issuer ca.pem -cert leaf.pem -CAfile ca.pem -no_nonce

cc "$source_dir/verify.c" "$objects"/*.o -Wl,--wrap=OCSP_basic_verify -Wl,--wrap=X509_STORE_CTX_get1_issuer -lssl -lcrypto -o verify
./verify
