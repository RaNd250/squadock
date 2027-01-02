// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using SquadDock.Core.Updates;

// Hosted-only read-only verification of the actual app ZIP. The release IDs
// are deliberately synthetic; this tool does not discover, download, install,
// execute, or authorize a release. No app or user content is ever initialized.
if (args.Length != 3 || !System.Text.RegularExpressions.Regex.IsMatch(args[1], @"\A[2-9][0-9]{3}\.(?:[1-9]|1[0-2])\.(?:0|[1-9][0-9]{0,2})\.0\z"))
    return 2;
var archive = new FileInfo(args[0]);
string version = args[1], commit = args[2];
string expected = $"Squadock-{version}-Windows-x64-UNSIGNED-BETA.zip";
if (archive.Name != expected || !archive.Exists) return 3;
using var stream = new FileStream(archive.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
var digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
stream.Position = 0;
var identity = new PortableReleaseIdentity(version, $"v{version}-beta.1", 900000000000001L,
    900000000000002L, archive.Name, stream.Length, digest, commit);
var verified = PortablePayloadArchive.Inspect(stream, identity);
Console.WriteLine($"Actual hosted app ZIP verified: {verified.Files.Count} files, SHA256={digest}, source={commit}");
return 0;
