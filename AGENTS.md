# Rule for changes

PullPing has two engines: Swift for the Mac (`Sources/`) and C# for Windows (`windows/`, rules in `windows/PORTING.md`).

**A change to what the core or the app decides, stores or says is done when the Swift side and the C# side both have it and both pass the vectors in `vectors/`.**

`swift test --filter VectorTests` turns red when the Swift code answers differently. When that is meant, write the vectors again with `WRITE_VECTORS=1 swift test --filter VectorTests`, read the diff, and make the C# side follow. Never edit the files by hand (`vectors/README.md`).
