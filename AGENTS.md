# Forever CLR servicing instructions

These instructions cover Forever CLR work on the integrated SDK in this fork. Target `release/8.0.1xx` for .NET 8 servicing changes.

- Use the owning component issue to record applicability to .NET 8, the backport commit and test results. Document the reason when an advisory is inapplicable. Check the integrated component commits and the assembled SDK against the reviewed fixes.
- Use one release for each stable .NET 10 servicing release. Map `10.0.P` to Forever CLR `8.0.(100 + P)` for P from 1 to 99. The central version policy defines SDK feature-band and package identities. [Version policy](https://github.com/marius-bughiu/dotnet#release-versions)
- Keep `Forever CLR` in human-readable text and `Forever.` in nuget.org IDs. Preserve assembly names, versions and public-key identities when re-identifying packages. Preserve upstream copyright, license and credits.
- Run a build or preview while reviewing fixes. Use the central release procedure only after all applicable advisories are resolved, the assembled artifacts contain the fixes, and the maintainer authorizes publication. [Release procedure](https://github.com/marius-bughiu/dotnet/blob/release/8.0.1xx/.github/fork-release/README.md)
