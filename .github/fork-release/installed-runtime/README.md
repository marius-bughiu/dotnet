# Verify the installed Forever CLR runtime

The Linux job runs on Ubuntu 24.04 from a freshly extracted canonical Linux SDK. The Windows job runs on Windows Server 2022 after successfully installing the canonical x64 EXE on a clean runner. Supply the sibling ZIP from that same Windows build. The driver checks the installed framework’s bytes against the archive before running the tests. Keep the fixture checkout separate from both the installation and the folder containing the driver.

The named GitHub Actions step is **Verify installed runtime advisory contracts**. Check out the runtime fork at the tested commit, then invoke the command below. Use the actual framework stamp from the selected distribution. The Linux VMR can assign its own runtime source stamp. Supply the immutable distribution build and SHA from the canonical candidate record. The invoking Actions run provides its own run ID and commit through the standard GitHub environment.

```bash
python3 evidence/installed_runtime.py \
  --root "$INSTALLED_DOTNET_ROOT" --source "$RUNTIME_FIXTURE_CHECKOUT" \
  --archive "$SDK_ARCHIVE" --archive-sha256 "$SDK_ARCHIVE_SHA256" \
  --fixture-sha "$RUNTIME_FIXTURE_SHA" --runtime-stamp "$PACKAGED_RUNTIME_SHA" \
  --build-run "$DISTRIBUTION_BUILD_URL" --build-sha "$DISTRIBUTION_SOURCE_SHA" \
  --out "$RUNNER_TEMP/installed-runtime-linux.json"
```

On Windows use the same arguments with PowerShell variables or environment values, add `--exe $env:INSTALLER_PATH --exe-sha256 $env:INSTALLER_SHA256`, and write a separate Windows JSON receipt. Upload both receipts after successful checks. Avoid mixing a VMR archive, installer EXE or ZIP from different candidate runs.

The runtime fixture checkout uses its pinned .NET 8 build SDK to compile existing xUnit tests and the small observation hook. The fork’s VSTest host setting selects the distribution’s installed `dotnet`. The process hook records CoreLib and the actual managed/native images for each test process that loads the selected fixture. Every required image must match its canonical framework path and archive SHA-256. A skip, missing required fixture, SDK fallback, or missing target module fails the run. The temporary receipt files and freshly built tests stay outside the installation.

| Issue | Linux | Windows |
| --- | --- | --- |
| 1, 4, 5 | Verify the three separately distributed libraries are absent from this SDK and its dependency manifests | Same inventory check |
| 2 | Valid delegated OCSP and normal non-revoked certificate cases against the installed OpenSSL shim | Verify the Unix shim is absent |
| 3 | Stored entry read bounds and direct ZIP64 field contracts | Same tests |
| 6 | Ordinary local Kerberos negotiations with the test KDC, including a valid PAC and a no-PAC control | Verify the Unix GSS shim is absent |
| 7 | Execute an ordinary loopback send through the Unix socket implementation and check the Windows-only packet state is absent | Packet pin completion and buffer-list ownership on the installed Windows implementation |
| 8 | Authenticated TLS endpoint binding and mutual TLS using the repository’s local test certificates | Same tests |
| 9, 11 | Verify the packaged Windows Schannel DLL is absent | Verify installed native digest and PE version, open and close its v2 API, and run the local QUIC stream test |
| 10 | JSON property, constructor and flags-name cache contracts | Same tests |

The TLS suite also runs the .NET 8 client-certificate selection fixture for runtime issue 31. It reuses client options over three ordinary local connections and covers the collection, callback, and explicitly selected certificate-context APIs.

The Linux runner needs the runtime repository’s normal test prerequisites, including Python 3, Git, libssl, MIT GSS/Kerberos and ICU. On Ubuntu install `libkrb5-dev libssl-dev libicu-dev zlib1g-dev` and retain the standard GitHub runner toolchain. The tests use an in-process test KDC and ephemeral test certificates. Set a 60-minute job timeout. Runtime issue numbers are local to the runtime fork. Optional package results belong to the separate package consumers.
