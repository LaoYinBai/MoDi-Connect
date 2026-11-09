# Historical Core 1.0 regression fixtures

These sources compile only into MoDi.Desktop.Tests. They preserve existing algorithm,
permission, teardown and compatibility regression assertions during C08 retirement.
They are not an application fallback, SDK dependency, product plugin or shipped asset.
The real desktop assembly has a reflection assertion rejecting these orchestrators and
a direct protocol codec reference. Current replacements live in NextCore product,
Audio and independent transport modules. Historical source remains recoverable at
parent commit 7b5ce60; no owner draft or historical tag was changed.
