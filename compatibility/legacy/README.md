# Retired implementation references

The default product is the independent .NET implementation in the root
`NetWiv.sln`. `NetWiv.sln.txt` preserves the retired solution as historical text;
its paths are relative to its former repository-root location. It is not a build
or fallback entry point. Archived workflow definitions are also text, so GitHub
Actions cannot execute them by default.

The old Core/Platform/CLI projects, Rust adapter, `packages/api`, old application
templates and upstream comparison fixtures remain in the repository for source
reference and provenance. They are not included in the default solution, package
allowlist or supported frontend contract. Maintainers may explicitly run a
comparison fixture against its documented fixed revision. The fixed benchmark
baseline and compatibility inventories are preserved; archival does not turn
unfinished replacement behavior into a compatibility pass.
