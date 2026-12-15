// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include <openssl/ocsp.h>
#include <openssl/pem.h>
#include <stdint.h>
#include <stdio.h>
#include <time.h>

extern int32_t CryptoNative_X509DecodeOcspToExpiration(
    const uint8_t*, int32_t, OCSP_REQUEST*, X509*, X509**, int32_t, int64_t*);

extern int __real_OCSP_basic_verify(OCSP_BASICRESP*, STACK_OF(X509)*, X509_STORE*, unsigned long);
static int verificationResult;
static int verificationCalls;
static unsigned long verificationFlags;

// Forward the success case to OpenSSL and substitute documented return values for other cases.
int __wrap_OCSP_basic_verify(OCSP_BASICRESP* response, STACK_OF(X509)* certificates, X509_STORE* store, unsigned long flags)
{
    verificationCalls++;
    verificationFlags = flags;
    if (verificationResult == 1)
    {
        return __real_OCSP_basic_verify(response, certificates, store, flags);
    }

    return verificationResult;
}

extern int32_t CryptoNative_X509StoreCtxResetForSignatureError(X509_STORE_CTX*, X509_STORE**);
extern int __real_X509_STORE_CTX_get1_issuer(X509**, X509_STORE_CTX*, X509*);
static X509_STORE_CTX* lookupContext;
static int lookupCalls;

int __wrap_X509_STORE_CTX_get1_issuer(X509** result, X509_STORE_CTX* context, X509* certificate)
{
    if (context != lookupContext)
        return __real_X509_STORE_CTX_get1_issuer(result, context, certificate);

    // Supply a valid, independently owned reference even on the simulated error.
    // Consuming this output would incorrectly replace the trust store.
    if (!X509_up_ref(certificate))
        return 0;
    *result = certificate;
    lookupCalls++;
    return -1;
}

static int CheckIssuerLookupError(X509* issuer)
{
    int passed = 0;
    X509_STORE* original = X509_STORE_new();
    X509_STORE* replacement = NULL;
    X509_STORE_CTX* context = X509_STORE_CTX_new();
    STACK_OF(X509)* untrusted = sk_X509_new_null();
    X509* duplicate = NULL;
    if (original == NULL || context == NULL || untrusted == NULL ||
        !X509_STORE_add_cert(original, issuer) ||
        !X509_STORE_CTX_init(context, original, issuer, untrusted) ||
        X509_verify_cert(context) != 1 || sk_X509_num(X509_STORE_CTX_get0_chain(context)) != 1)
        goto cleanup;

    X509_STORE_CTX_set_error_depth(context, 0);
    lookupContext = context;
    int reset = CryptoNative_X509StoreCtxResetForSignatureError(context, &replacement);
    lookupContext = NULL;
    if (reset == 1)
        duplicate = X509_STORE_CTX_get0_cert(context);

    passed = reset == 1 && lookupCalls == 1 && replacement == NULL &&
             X509_STORE_CTX_get0_store(context) == original && X509_verify_cert(context) == 1;
    if (lookupCalls == 1 && replacement == NULL)
        X509_free(issuer); // Release the test double's unused reference.

cleanup:
    X509_STORE_CTX_free(context);
    X509_free(duplicate);
    sk_X509_pop_free(untrusted, X509_free);
    X509_STORE_free(replacement);
    X509_STORE_free(original);
    return passed;
}

static X509* ReadCertificate(const char* fileName)
{
    FILE* file = fopen(fileName, "rb");
    if (file == NULL)
        return NULL;

    X509* certificate = PEM_read_X509(file, NULL, NULL, NULL);
    fclose(file);
    return certificate;
}

int main(void)
{
    X509* leaf = ReadCertificate("leaf.pem");
    X509* issuer = ReadCertificate("ca.pem");
    FILE* file = fopen("response.der", "rb");
    if (leaf == NULL || issuer == NULL || file == NULL)
        return 1;

    uint8_t response[8192];
    int32_t length = (int32_t)fread(response, 1, sizeof(response), file);
    int complete = feof(file) && !ferror(file);
    fclose(file);
    if (!complete || length <= 0)
        return 1;

    int results[] = {1, 0, -1};
    for (size_t i = 0; i < sizeof(results) / sizeof(results[0]); i++)
    {
        verificationResult = results[i];
        verificationCalls = 0;
        verificationFlags = (unsigned long)-1;
        int64_t expiration = 0;
        int decoded = CryptoNative_X509DecodeOcspToExpiration(response, length, NULL, leaf, &issuer, 1, &expiration);
        if (verificationCalls != 1 || verificationFlags != 0 || decoded != (verificationResult == 1) ||
            (decoded && expiration <= time(NULL)))
        {
            fprintf(stderr, "verification=%d flags=%lu calls=%d decoded=%d\n",
                    verificationResult, verificationFlags, verificationCalls, decoded);
            return 1;
        }

        printf("Verified OpenSSL return %d and standard verification flags\n", verificationResult);
    }

    if (!CheckIssuerLookupError(issuer))
    {
        fprintf(stderr, "Issuer lookup error did not preserve the trust store\n");
        return 1;
    }
    puts("Verified issuer lookup error keeps the original trust store");

    X509_free(leaf);
    X509_free(issuer);
    return 0;
}
