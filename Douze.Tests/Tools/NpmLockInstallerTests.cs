using System.Collections.Concurrent;
using Douze.Progress;
using Douze.Tools;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Tools;

public sealed class NpmLockInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "douze-tests", Guid.NewGuid().ToString("N"), "packages");
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _log = new();
    private readonly FakeRegistry _registry = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpmLockInstaller Installer() => new(_root, (level, message) => _log.Enqueue((level, message)));

    private (string Url, string Integrity) PublishPackage(string package, string version, params (string Name, string Content)[] files)
    {
        var tarball = FakeRegistry.Tarball(files);
        var path = _registry.Publish(package, version, tarball);
        return (new Uri(_registry.Url, path["/registry/".Length..]).AbsoluteUri, FakeRegistry.Sri(tarball));
    }

    [Fact]
    public void ParsesV3LockfileSkipsDevAndDevOptionalAndOrdersNestedNodeModules()
    {
        var integrity = FakeRegistry.Sri("abc"u8.ToArray());
        var json = $$"""
        {
          "name": "site",
          "lockfileVersion": 3,
          "packages": {
            "": { "name": "site" },
            "node_modules/a/node_modules/b": {
              "version": "1.0.0",
              "resolved": "https://registry.npmjs.org/b/-/b-1.0.0.tgz",
              "integrity": "{{integrity}}"
            },
            "node_modules/a": {
              "version": "2.0.0",
              "resolved": "https://registry.npmjs.org/a/-/a-2.0.0.tgz",
              "integrity": "{{integrity}}",
              "hasInstallScript": true
            },
            "node_modules/playwright": {
              "version": "1.0.0",
              "resolved": "https://registry.npmjs.org/playwright/-/playwright-1.0.0.tgz",
              "integrity": "{{integrity}}",
              "dev": true
            },
            "node_modules/fsevents": {
              "version": "2.0.0",
              "resolved": "https://registry.npmjs.org/fsevents/-/fsevents-2.0.0.tgz",
              "integrity": "{{integrity}}",
              "devOptional": true
            }
          }
        }
        """;

        var lockFile = NpmLockFile.Parse(json, "package-lock.json", "linux-x64");

        Assert.Equal(2, lockFile.DevCount);
        Assert.Equal(["node_modules/a", "node_modules/a/node_modules/b"], lockFile.Packages.Select(x => x.Path));
        Assert.True(lockFile.Packages[0].HasInstallScript);
        Assert.False(lockFile.Packages[1].HasInstallScript);
    }

    [Fact]
    public void FiltersOptionalPackagesByOsAndCpu()
    {
        var integrity = FakeRegistry.Sri("abc"u8.ToArray());
        var json = $$"""
        {
          "lockfileVersion": 3,
          "packages": {
            "": {},
            "node_modules/mac-only": {
              "resolved": "https://registry.npmjs.org/mac-only/-/mac-only-1.0.0.tgz",
              "integrity": "{{integrity}}",
              "optional": true,
              "os": ["darwin"]
            },
            "node_modules/not-win": {
              "resolved": "https://registry.npmjs.org/not-win/-/not-win-1.0.0.tgz",
              "integrity": "{{integrity}}",
              "optional": true,
              "os": ["!win32"]
            },
            "node_modules/arm-only": {
              "resolved": "https://registry.npmjs.org/arm-only/-/arm-only-1.0.0.tgz",
              "integrity": "{{integrity}}",
              "optional": true,
              "cpu": ["arm64"]
            },
            "node_modules/missing-resolved": {
              "optional": true
            }
          }
        }
        """;

        var linuxX64 = NpmLockFile.Parse(json, "package-lock.json", "linux-x64");
        Assert.Equal(["node_modules/not-win"], linuxX64.Packages.Select(x => x.Path));

        var osxArm64 = NpmLockFile.Parse(json, "package-lock.json", "osx-arm64");
        Assert.Equal(["node_modules/arm-only", "node_modules/mac-only", "node_modules/not-win"], osxArm64.Packages.Select(x => x.Path));

        var winX64 = NpmLockFile.Parse(json, "package-lock.json", "win-x64");
        Assert.Empty(winX64.Packages);
    }

    [Fact]
    public void RejectsInvalidLockfilesLinksTraversalAndInsecureUrls()
    {
        var integrity = FakeRegistry.Sri("abc"u8.ToArray());

        var v1 = Assert.Throws<DouzeException>(() => NpmLockFile.Parse("""{"lockfileVersion": 1, "dependencies": {}}""", "package-lock.json"));
        Assert.Contains("lockfileVersion 1", v1.Message);

        var link = Assert.Throws<DouzeException>(() => NpmLockFile.Parse("""{"lockfileVersion": 3, "packages": {"node_modules/local": {"link": true}}}""", "package-lock.json"));
        Assert.Contains("workspace link", link.Message);

        var traversal = Assert.Throws<DouzeException>(() => NpmLockFile.Parse($$"""{"lockfileVersion": 3, "packages": {"node_modules/../evil": {"resolved": "https://registry.npmjs.org/e/-/e-1.0.0.tgz", "integrity": "{{integrity}}" } } }""", "package-lock.json"));
        Assert.Contains("invalid package path", traversal.Message);

        var http = Assert.Throws<DouzeException>(() => NpmLockFile.Parse($$"""{"lockfileVersion": 3, "packages": {"node_modules/pkg": {"resolved": "http://example.com/pkg.tgz", "integrity": "{{integrity}}" } } }""", "package-lock.json"));
        Assert.Contains("https is required", http.Message);

        var noIntegrity = Assert.Throws<DouzeException>(() => NpmLockFile.Parse("""{"lockfileVersion": 3, "packages": {"node_modules/pkg": {"resolved": "https://registry.npmjs.org/p/-/p-1.0.0.tgz"}}}""", "package-lock.json"));
        Assert.Contains("no 'integrity'", noIntegrity.Message);
    }

    [Fact]
    public async Task DownloadsUnpacksNestedTreeAndReusesStoreAcrossLockUpdates()
    {
        var pkgAFiles = new[]
        {
            ("package/package.json", """{"name":"pkg-a","main":"index.js"}"""),
            ("package/index.js", "export const a = 1;"),
        };
        var pkgB1Files = new[]
        {
            ("package/package.json", """{"name":"pkg-b","main":"index.js"}"""),
            ("package/index.js", "export const b = 'v1';"),
        };
        var pkgB2Files = new[]
        {
            ("package/package.json", """{"name":"pkg-b","main":"index.js"}"""),
            ("package/index.js", "export const b = 'v2';"),
        };

        var (urlA, sriA) = PublishPackage("pkg-a", "1.0.0", pkgAFiles);
        var (urlB1, sriB1) = PublishPackage("pkg-b", "1.0.0", pkgB1Files);
        var (urlB2, sriB2) = PublishPackage("pkg-b", "2.0.0", pkgB2Files);

        var lock1 = NpmLockFile.Parse($$"""
        {
          "lockfileVersion": 3,
          "packages": {
            "": {},
            "node_modules/pkg-a/node_modules/pkg-b": {
              "resolved": "{{urlB1}}",
              "integrity": "{{sriB1}}"
            },
            "node_modules/pkg-a": {
              "resolved": "{{urlA}}",
              "integrity": "{{sriA}}"
            }
          }
        }
        """, "package-lock.json");

        var nodeModules1 = await Installer().InstallAsync(lock1, "package-lock.json", Ct);

        Assert.Equal("export const a = 1;", await File.ReadAllTextAsync(Path.Combine(nodeModules1, "pkg-a", "index.js"), Ct));
        Assert.Equal("export const b = 'v1';", await File.ReadAllTextAsync(Path.Combine(nodeModules1, "pkg-a", "node_modules", "pkg-b", "index.js"), Ct));
        Assert.Equal(2, _registry.Requests.Count);

        // Second install of the same lockfile makes no requests.
        Assert.Equal(nodeModules1, Installer().FindInstalled(lock1));
        Assert.Equal(nodeModules1, await Installer().InstallAsync(lock1, "package-lock.json", Ct));
        Assert.Equal(2, _registry.Requests.Count);

        // Bumping pkg-b only downloads pkg-b 2.0.0; pkg-a comes from the tarball store.
        var lock2 = NpmLockFile.Parse($$"""
        {
          "lockfileVersion": 3,
          "packages": {
            "": {},
            "node_modules/pkg-a": {
              "resolved": "{{urlA}}",
              "integrity": "{{sriA}}"
            },
            "node_modules/pkg-a/node_modules/pkg-b": {
              "resolved": "{{urlB2}}",
              "integrity": "{{sriB2}}"
            }
          }
        }
        """, "package-lock.json");

        var nodeModules2 = await Installer().InstallAsync(lock2, "package-lock.json", Ct);

        Assert.NotEqual(nodeModules1, nodeModules2);
        Assert.Equal("export const b = 'v2';", await File.ReadAllTextAsync(Path.Combine(nodeModules2, "pkg-a", "node_modules", "pkg-b", "index.js"), Ct));
        Assert.Equal(3, _registry.Requests.Count);
    }

    [Fact]
    public async Task FailsOnIntegrityMismatchAndLeavesNoTreeBehind()
    {
        var (url, _) = PublishPackage("bad", "1.0.0", ("package/index.js", "export const ok = true;"));
        var wrongIntegrity = FakeRegistry.Sri("something else"u8.ToArray());

        var lockFile = NpmLockFile.Parse($$"""
        {
          "lockfileVersion": 3,
          "packages": {
            "": {},
            "node_modules/bad": {
              "resolved": "{{url}}",
              "integrity": "{{wrongIntegrity}}"
            }
          }
        }
        """, "package-lock.json");

        var e = await Assert.ThrowsAsync<DouzeException>(() => Installer().InstallAsync(lockFile, "package-lock.json", Ct));
        Assert.Contains("does not match its integrity", e.Message);
        Assert.Null(Installer().FindInstalled(lockFile));
        Assert.False(Directory.Exists(Installer().GetTreeFolder(lockFile)));
    }

    [Fact]
    public async Task RequirementTransitionsFromInstallableToFoundAndReportsMissing()
    {
        var files = new[] { ("package/index.js", "export const x = 42;") };
        var (url, sri) = PublishPackage("mini", "1.0.0", files);
        var json = System.Text.Encoding.UTF8.GetBytes($$"""
        {
          "lockfileVersion": 3,
          "packages": {
            "": {},
            "node_modules/mini": {
              "resolved": "{{url}}",
              "integrity": "{{sri}}"
            }
          }
        }
        """);

        var missing = new NpmPackagesRequirement("missing.json", "/missing.json", Installer(), _ => ValueTask.FromResult<byte[]?>(null), "fix packages");
        Assert.Equal(RequirementState.Missing, (await missing.CheckAsync(Ct)).State);

        var requirement = new NpmPackagesRequirement("package-lock.json", "/package-lock.json", Installer(), _ => ValueTask.FromResult<byte[]?>(json), "fix packages");
        Assert.Equal(RequirementState.Installable, (await requirement.CheckAsync(Ct)).State);
        Assert.Empty(_registry.Requests);

        var installed = await requirement.InstallAsync(Ct);
        Assert.True(File.Exists(Path.Combine(installed, "mini", "index.js")));
        Assert.Equal(RequirementStatus.Found("1 package", installed), await requirement.CheckAsync(Ct));
    }

    public void Dispose()
    {
        _registry.Dispose();

        try
        {
            Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
