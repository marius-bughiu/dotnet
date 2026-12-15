# Forever CLR servicing instructions

These instructions cover Forever CLR work on the integrated SDK in this fork. Target `release/8.0.1xx` for .NET 8 servicing changes.

- Use the owning component issue to record applicability to .NET 8, the backport commit and test results. Document the reason when an advisory is inapplicable. Check the integrated component commits and the assembled SDK against the reviewed fixes.
- Use one regular release for each stable .NET 10 servicing update. Map `10.0.P` to `8.0.(1000 + 10 × P + R)` with P from 1 to 99. Revision R starts at 0 and increases through 9 for corrections to a published release. The central version policy defines SDK feature-band and package identities. [Version policy](https://github.com/marius-bughiu/dotnet#release-versions)
- Keep `Forever CLR` in human-readable text and `Forever.` in nuget.org IDs. Preserve assembly names, versions and public-key identities when re-identifying packages. Preserve upstream copyright, license and credits.
- Run a build or preview while reviewing fixes. Use the central release procedure only after all applicable advisories are resolved, the assembled artifacts contain the fixes, and the maintainer authorizes publication. [Release procedure](https://github.com/marius-bughiu/dotnet/blob/release/8.0.1xx/.github/fork-release/README.md)
