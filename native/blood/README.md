# Optional Rust and Blood checkpoint helper

Federation compresses intermediate library saves automatically. The default .NET compressor works on all supported hosts. Most people should keep it. On Linux x64 the experimental helper uses Rust for bounded input and output and Blood for gzip compression. It prioritizes disk space. It can take longer than built-in compression.

To try it, install the official fork ZIP on Linux x64 and set `FEDERATION_BLOOD_CHECKPOINTS=1` in Jellyfin's service environment. Restart Jellyfin. The packaged `native/linux-x64/federation-pack` needs execute permission for the Jellyfin service. If your installer removed execute permission or the helper is unavailable, the plugin logs a warning and continues with built-in compression. Unset the variable and restart to return to the default.

The helper runs in a separate process with an empty environment. It reads serialized catalog data from standard input and writes gzip members to standard output in 1 MiB blocks. Using the same 136 MB synthetic cache with repetitive descriptions, this reduced the earlier helper’s 6.07 MB output to 5.72 MB. The full saved JSON is unchanged. The plugin checks the decoded output against the original data before accepting it. It uses the managed reader on restart regardless of the writer. The helper has no role in authentication, choosing a source, or playing video.

## Recovery

On a fresh import the first save establishes a plain JSON file. During long indexed downloads the plugin checks progress every 2,000 titles by default. It saves at the first boundary and then at the first boundary after 10 seconds or five intervals, whichever comes first. A hard stop on a fast link may require downloading roughly 10,000 recent titles again. Slower connections are checked at each boundary. The previous schedule saved every 2,000 titles regardless of speed.

The `.progress` file can hold a complete compressed checkpoint or the latest committed incremental changes. The Rust and Blood helper only compresses checkpoints. Before a checkpoint replaces incremental changes, the plugin commits those changes to the base JSON. It checks both file fingerprints when restoring changes. A normal stop also consolidates committed changes for older builds. Keep the JSON and any matching `.progress` file together in backups. See [Saving changes and backups](../../README.md#saving-changes-and-backups).

## Build and verify

The release uses [Blood 0.0.25](https://github.com/anomalyco/blood/releases/tag/v0.0.25) and Rust 1.101.0 with its standard library documentation for Linux x64, with Clang from Zig 0.15.2 targeting x86_64-unknown-linux-gnu. Set BLOOD_SDK to the extracted SDK directory and BLOOD_CC to your Clang executable. From the repository root run the following commands.

```sh
export PATH="$BLOOD_SDK:$PATH"
bash native/blood/build.sh
dotnet build PlexPlugin/Jellyfin.Plugin.FederationPlex.csproj -c Release --no-incremental
dotnet build Tests -c Release -p:BuildProjectReferences=false
mkdir -p Tests/bin/Release/net10.0/native/linux-x64
cp artifacts/friends/federation-pack Tests/bin/Release/net10.0/native/linux-x64/
dotnet test Tests --no-build -c Release
FEDERATION_BLOOD_CHECKPOINTS=1 FEDERATION_TEST_BLOOD=1 dotnet test Tests --no-build -c Release
python3 scripts/package_friends.py artifacts/friends/federation-pack "$BLOOD_SDK"
python3 scripts/release_prepare.py verify 1.8.0 artifacts/friends/release/Jellyfin.Federation.zip
```

The build compiles the version-matched Plex integration separately. Companion is unchanged. The verifier checks the release archive against the build, the catalog and the pinned helper and notice hashes in SHA256SUMS. The packager refuses to replace a published catalog checksum with a different build.
