// Release packager — a .NET 10 file-based app (dotnet run build/release.cs).
// Produces the release artifacts under dist\ from fresh stage dirs:
//   1. launcher-board-<version>-win-x64.zip                     self-contained single-file exe (no .NET install needed)
//   2. launcher-board-<version>-win-x64-framework-dependent.zip framework-dependent single-file exe (.NET 10 runtime required)
//   3. launcher-board-<version>-osx-arm64.tar.gz                  launcher-board.app, self-contained (Apple Silicon)
// <version> is the csproj's version: a release tag is "v" plus that value, and the app bundle
// carries it too, so one release has one identity.
// The document face (README pair + LICENSE + sample manifest + screenshot) and THIRD-PARTY-NOTICES.txt
// ride in every artifact — the READMEs link the sample and the screenshot, so without them those links
// dangle inside the artifact, and the notices carry the licenses of everything else that ships. No debug
// symbols are produced: they would only record the build machine's directories, and none would ship
// anyway. On Windows the stage also loses its stray subdirectories. The macOS bundle is a tarball on
// purpose, not a zip: a tar carries the Unix execute bits a zip written on Windows cannot, so the app is
// runnable right after extraction.
// Run it from the clone root (the dir holding src/ and build/): `dotnet run build/release.cs`.
// Optional `--rid <rid>` narrows the run to one runtime identifier — win-x64, osx-arm64, or
// osx-x64, the Intel bundle, which is not part of the default set (win-x64 still yields both of
// its zip forms); optional `--out <dir>` redirects the dist folder (CI-friendly); default is <root>/dist.
// The project is multi-targeted, so every publish names its framework: both TFMs are read from the
// csproj (TargetFrameworks, the single source) and never copied into here. Any host builds the whole
// set — the SDK publishes across OSes (the csproj opts the Windows target in on other hosts), and
// the tar entries carry their Unix modes explicitly instead of reading them off the disk.
// Everything stays within the standard dotnet toolchain — no node, no shell script.
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
const UnixFileMode ReadMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

// Root = nearest ancestor of CWD holding the project file — the one file every build here needs,
// so a checkout of this repository always has it and a partial one never gets this far.
// Same walk-up convention as the selftest fixtures; works from any subdirectory too.
var surface = new DirectoryInfo(Environment.CurrentDirectory);
while (surface != null && !File.Exists(Path.Combine(surface.FullName, "src", "LauncherBoard", "LauncherBoard.csproj")))
    surface = surface.Parent;
if (surface == null)
{
    Die("no release surface found: walk up from CWD hit the filesystem root without src/LauncherBoard/LauncherBoard.csproj");
    return; // Die exits, but keep the flow compiler-provable
}
var rootPath = surface.FullName;
var proj = Path.Combine(rootPath, "src", "LauncherBoard");

// Arguments first, before anything is deleted: an unknown switch is a typo, and a typo'd --out
// must not send the run into the default dist folder.
//   --out <dir>   dist folder (default <root>/dist). Fresh per run — artifacts always rebuild from scratch.
//   --rid <rid>   one runtime identifier (default: the two below)
string[] defaultRids = ["win-x64", "osx-arm64"];
string[] knownRids = ["win-x64", "osx-arm64", "osx-x64"];
string? outArg = null;
string? ridArg = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--out" && i + 1 < args.Length) outArg = args[++i];
    else if (args[i] == "--rid" && i + 1 < args.Length) ridArg = args[++i];
    else Die($"unknown or incomplete argument '{args[i]}' (usage: [--rid <rid>] [--out <dir>])");
}
if (ridArg is not null && !knownRids.Contains(ridArg))
    Die($"unknown rid '{ridArg}' (known: {string.Join(" / ", knownRids)})");
var dist = Path.GetFullPath(outArg ?? Path.Combine(rootPath, "dist"));

var (winTfm, macTfm) = TargetFrameworks();
// One version for the whole release: the artifact names, the app bundle and the tag a release
// is cut with all read the csproj, and no argument overrides it, so they cannot disagree.
var version = ReleaseVersion();

if (Directory.Exists(dist)) Directory.Delete(dist, recursive: true);
Directory.CreateDirectory(dist);

// Document face = repo face parity: consumer README pair + LICENSE + sample manifest + screenshot
string[] faceFiles = ["README.md", "README.zh-CN.md", "LICENSE", "launchers.sample.toml", "screenshot.png"];
const string NoticesFile = "THIRD-PARTY-NOTICES.txt";
// frameworks whose Release intermediates were already dropped in this run (see Publish)
var cleanedFrameworks = new HashSet<string>(StringComparer.Ordinal);

var artifacts = new List<string>();
foreach (var rid in ridArg is null ? defaultRids : [ridArg])
{
    if (rid == "win-x64") BuildWindows();
    else BuildMacBundle(rid);
}

foreach (var f in artifacts)
    Console.WriteLine($"[release] {Path.GetFileName(f)}  {new FileInfo(f).Length / 1048576.0:F1} MB");
Console.WriteLine($"[release] done — artifacts in {dist}");

return;

// Windows: one RID, two forms out of the same publish recipe — self-contained and framework-dependent.
void BuildWindows()
{
    const string rid = "win-x64";
    var stageSc = Path.Combine(dist, "stage-sc");
    var stageRt = Path.Combine(dist, "stage-rt");

    Publish(stageSc, winTfm, rid, "true");
    StripAndFace(stageSc);
    File.WriteAllText(Path.Combine(stageSc, NoticesFile), Notices(winTfm, rid, selfContained: true), new UTF8Encoding(false));
    var zipSc = Path.Combine(dist, $"launcher-board-{version}-{rid}.zip");
    ZipFile.CreateFromDirectory(stageSc, zipSc);

    Publish(stageRt, winTfm, rid, "false");
    StripAndFace(stageRt);
    File.WriteAllText(Path.Combine(stageRt, NoticesFile), Notices(winTfm, rid, selfContained: false), new UTF8Encoding(false));
    // the framework-dependent form is the one that carries a suffix: the self-contained zip is
    // what a reader takes by default, the other is the smaller download for a machine that
    // already has the runtime
    var zipRt = Path.Combine(dist, $"launcher-board-{version}-{rid}-framework-dependent.zip");
    ZipFile.CreateFromDirectory(stageRt, zipRt);

    // stage dirs were only zip inputs — drop them so dist\ holds just the artifacts
    Directory.Delete(stageSc, recursive: true);
    Directory.Delete(stageRt, recursive: true);
    artifacts.Add(zipSc);
    artifacts.Add(zipRt);
}

// macOS: one self-contained publish per RID (osx-arm64 or osx-x64), wrapped as launcher-board.app
// and tarred with explicit Unix modes (directories and executables 0755, the rest 0644) whatever the
// host wrote to disk — the modes are the reason this is a tar and not a zip.
void BuildMacBundle(string rid)
{
    var stage = Path.Combine(dist, $"stage-{rid}");
    var bundle = Path.Combine(stage, "launcher-board.app");
    var macos = Path.Combine(bundle, "Contents", "MacOS");
    Publish(macos, macTfm, rid, "true");
    if (!File.Exists(Path.Combine(macos, "launcher-board")))
        Die($"publish produced no launcher-board bundle executable in {macos}");

    foreach (var pdb in new DirectoryInfo(macos).EnumerateFiles("*.pdb"))
        pdb.Delete();
    var plist = Path.Combine(bundle, "Contents", "Info.plist");
    // The literal carries the checkout's line endings (CRLF on a Windows tree); the plist
    // ships with LF from every host, so the artifact does not depend on where it was packed.
    // The bundle carries the numbers of the version only: macOS reads both version keys as
    // numbers separated by periods, so a pre-release label stays out of them.
    File.WriteAllText(plist, InfoPlist(version.Split('-')[0]).Replace("\r\n", "\n", StringComparison.Ordinal));
    LintPlist(plist);
    CopyFace(stage);
    File.WriteAllText(Path.Combine(stage, NoticesFile), Notices(macTfm, rid, selfContained: true), new UTF8Encoding(false));

    // the stage was only a tar input — drop it so dist\ holds just the artifacts
    var tarGz = Path.Combine(dist, $"launcher-board-{version}-{rid}.tar.gz");
    TarDirectory(stage, tarGz);
    Directory.Delete(stage, recursive: true);
    artifacts.Add(tarGz);
}

// The windows and the plain entry of the csproj's TargetFrameworks (dotnet msbuild -getProperty):
// each artifact's framework follows the project file, so a TFM bump is a one-place change.
(string Win, string Mac) TargetFrameworks()
{
    var tfms = Capture("msbuild", proj, "-getProperty:TargetFrameworks")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var win = tfms.FirstOrDefault(t => t.Contains("windows", StringComparison.OrdinalIgnoreCase));
    var mac = tfms.FirstOrDefault(t => !t.Contains("windows", StringComparison.OrdinalIgnoreCase));
    if (win is null || mac is null)
        Die($"cannot find both target frameworks in {proj}: TargetFrameworks read back as '{string.Join("; ", tfms)}'");
    return (win!, mac!);
}

void Publish(string stage, string tfm, string rid, string selfContained)
{
    Console.WriteLine($"[release] dotnet publish → {Path.GetFileName(stage)} ({rid}, {tfm}, self-contained {selfContained}) …");
    // -p:SelfContained= instead of the --self-contained flag: the .NET 10 CLI parser drops the
    // boolean when another -p: option follows it (dotnet/sdk#51888, #52070) — the property form is immune.
    // No debug symbols: the compiler records the pdb's own path in the module's debug directory,
    // and no source-path mapping covers that path, so symbols would put the build machine's
    // directories into the artifact. Intermediates left by a build that did produce symbols
    // would be reused as they are — MSBuild does not run the compiler again when only its
    // options changed — so each framework's Release intermediates go before its first publish
    // of the run.
    if (cleanedFrameworks.Add(tfm))
    {
        var intermediates = Path.Combine(proj, "obj", "Release", tfm);
        if (Directory.Exists(intermediates)) Directory.Delete(intermediates, recursive: true);
    }
    Dotnet("publish", proj, "-c", "Release", "-f", tfm, "-r", rid, $"-p:SelfContained={selfContained}",
        "-p:PublishSingleFile=true", "-p:DebugType=none", "-p:DebugSymbols=false", "-o", stage);
}

// Single-file builds bundle natives too, so the stage holds almost nothing else; the native
// packages still drop their *.pdb into it (dead weight for the recipient), and stray
// subdirectories go as well.
void StripAndFace(string stage)
{
    if (!File.Exists(Path.Combine(stage, "launcher-board.exe")))
        Die($"publish produced no launcher-board.exe in {stage}");
    foreach (var entry in new DirectoryInfo(stage).EnumerateFileSystemInfos())
    {
        if (entry is DirectoryInfo d) d.Delete(recursive: true);
        else if (entry.Name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) entry.Delete();
    }
    CopyFace(stage);
}

void CopyFace(string stage)
{
    foreach (var f in faceFiles)
    {
        var src = Path.Combine(rootPath, f);
        if (!File.Exists(src)) Die($"document face file missing: {f}");
        File.Copy(src, Path.Combine(stage, Path.GetFileName(f)));
    }
}

// Bundle manifest. LSUIElement = accessory app: no Dock icon, the menu-bar icon is the
// presence (the Windows tray twin). The bundle id must match the login item the app writes
// for start-at-login, so the system and the app read as one identity.
// The floor follows the .NET 10 support matrix (macOS 14 Sonoma and later); macOS 12
// and 13 are not supported runtimes for it, so the bundle must not claim them.
// Comments must stay OUT of the literal below: XML has no // comments, and a stray //
// line is malformed plist that LaunchServices refuses (LintPlist rejects it at pack time).
string InfoPlist(string version) => $$"""
    <?xml version="1.0" encoding="UTF-8"?>
    <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
    <plist version="1.0">
    <dict>
      <key>CFBundleName</key>
      <string>launcher-board</string>
      <key>CFBundleDisplayName</key>
      <string>launcher-board</string>
      <key>CFBundleIdentifier</key>
      <string>io.github.catheadowl.launcher-board</string>
      <key>CFBundleExecutable</key>
      <string>launcher-board</string>
      <key>CFBundlePackageType</key>
      <string>APPL</string>
      <key>CFBundleShortVersionString</key>
      <string>{{version}}</string>
      <key>CFBundleVersion</key>
      <string>{{version}}</string>
      <key>LSMinimumSystemVersion</key>
      <string>14.0</string>
      <key>LSUIElement</key>
      <true/>
      <key>NSHighResolutionCapable</key>
      <true/>
    </dict>
    </plist>

    """;

// Tar the whole stage tree with explicit Unix modes (directories and executables 0755,
// the rest 0644): the modes are the reason this is a tar and not a zip.
void TarDirectory(string dir, string tarGz)
{
    using var gz = new GZipStream(File.Create(tarGz), CompressionLevel.Fastest);
    using var tar = new TarWriter(gz, leaveOpen: false);
    var rootDir = new DirectoryInfo(dir);
    foreach (var d in rootDir.EnumerateDirectories("*", SearchOption.AllDirectories))
        tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, Rel(d.FullName)) { Mode = DirMode });
    foreach (var f in rootDir.EnumerateFiles("*", SearchOption.AllDirectories))
    {
        // createdump (crash-dump collector shipped by the self-contained runtime) is a
        // program too; without the execute bit it fails silently when a crash happens
        var executable = f.Name is "launcher-board" or "dt-pty-host" or "createdump";
        using var stream = f.OpenRead();
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, Rel(f.FullName)) { DataStream = stream, Mode = executable ? DirMode : ReadMode });
    }

    string Rel(string full) => Path.GetRelativePath(dir, full).Replace('\\', '/');
}

// The bundle manifest must parse before it is tarred: a malformed plist is refused
// by LaunchServices and the app silently never starts. Every host this packager
// runs on gets the XML well-formedness check plus the one rule that covers a
// comment line left inside the literal; macOS adds plutil, the system's own plist
// parser, for the structure itself.
void LintPlist(string path)
{
    // DtdProcessing.Ignore: the plist declares the Apple DTD by URL, and parsing
    // it would put a network round trip inside the pack (or fail offline)
    using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
    XDocument doc;
    try { doc = XDocument.Load(reader); }
    catch (XmlException e) { Die($"Info.plist is not well-formed XML, LaunchServices would refuse the bundle: {e.Message}"); return; }

    // Containers hold elements only; text belongs to the leaf values (string,
    // integer, ...). Text inside a container is well-formed XML, so the parser
    // alone lets it through, while every plist reader rejects it.
    var stray = doc.Descendants().Where(e => e.Name.LocalName is "plist" or "dict" or "array")
        .SelectMany(e => e.Nodes()).OfType<XText>()
        .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Value));
    if (stray is not null)
        Die($"Info.plist carries text a plist cannot hold (a comment left inside the literal?): \"{stray.Value.Trim()}\"");

    if (!OperatingSystem.IsMacOS()) return;

    var psi = new ProcessStartInfo("plutil") { RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("-lint");
    psi.ArgumentList.Add(path);
    var p = Process.Start(psi)!;
    var stderr = p.StandardError.ReadToEndAsync();
    var stdout = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0)
        Die($"Info.plist is not a valid plist, LaunchServices would refuse the bundle: {(stdout + stderr.Result).Trim()}");
    Console.WriteLine("[release] Info.plist lints clean (plutil: OK)");
}

// The csproj's version: VersionPrefix, plus "-<VersionSuffix>" when the project declares one
// (a pre-release). A value that is not a release version stops the pack instead of naming the
// artifacts after it.
string ReleaseVersion()
{
    var prefix = Capture("msbuild", proj, "-getProperty:VersionPrefix");
    var suffix = Capture("msbuild", proj, "-getProperty:VersionSuffix");
    var value = suffix.Length == 0 ? prefix : $"{prefix}-{suffix}";
    if (!Regex.IsMatch(value, @"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$"))
        Die($"'{value}' read from the csproj is not a release version (expected major.minor.build or major.minor.build-pre-release)");
    return value;
}

// dotnet with stdout captured and returned whole (property reads, item listings); stderr passes through.
string Run(params string[] args)
{
    var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true };
    foreach (var a in args) psi.ArgumentList.Add(a);
    psi.WorkingDirectory = rootPath;
    var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) Environment.Exit(p.ExitCode);
    return stdout;
}

// A property value is the last line of the output; anything above is engine noise.
string Capture(params string[] args)
{
    var lines = Run(args).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return lines.Length > 0 ? lines[^1] : "";
}

void Dotnet(params string[] args)
{
    var psi = new ProcessStartInfo("dotnet");
    foreach (var a in args) psi.ArgumentList.Add(a);
    psi.WorkingDirectory = rootPath;
    var p = Process.Start(psi)!;
    p.WaitForExit();
    if (p.ExitCode != 0) Environment.Exit(p.ExitCode);
}

void Die(string message)
{
    Console.Error.WriteLine($"[release] {message}");
    Environment.Exit(1);
}

// THIRD-PARTY-NOTICES.txt is the license side of what an artifact ships. The SDK has no generator
// and the usual tools only report license types, so the file is assembled from what the restore
// already put on disk. project.assets.json names the packages whose files went into this publish
// (one target = framework + runtime identifier; runtime, native and resources assets ship, compile
// and build assets never do) and each package's nuspec declares its license and copyright. A
// license is printed as the standard text of its expression — MIT once for all of its components,
// the others per component because their text carries the copyright line — and an expression
// this packager has no text for stops the pack instead of shipping a notice gap. A package that
// carries its own license or notice files, as the native libraries do, has them reproduced verbatim.
// A self-contained artifact also bundles the .NET runtime, so its runtime pack is listed too.
string Notices(string tfm, string rid, bool selfContained)
{
    using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(proj, "obj", "project.assets.json")));
    var root = assets.RootElement;
    var cache = root.GetProperty("packageFolders").EnumerateObject().First().Name;
    if (!root.GetProperty("targets").TryGetProperty($"{tfm}/{rid}", out var target))
        Die($"project.assets.json has no {tfm}/{rid} target: the notices list the packages this publish shipped");
    var libraries = root.GetProperty("libraries");

    // _._ is NuGet's "nothing to copy here" placeholder: a package holding only it ships no file.
    bool Ships(JsonElement package) => new[] { "runtime", "native", "resources" }.Any(kind =>
        package.TryGetProperty(kind, out var files)
        && files.EnumerateObject().Any(file => !file.Name.EndsWith("/_._", StringComparison.Ordinal)));

    // One package = one component: its declared license, its copyright line (the nuspec's, or
    // its authors when the nuspec names none), and the license / notice files it carries.
    Component ReadPackage(string id, string version, string dir)
    {
        var nuspecs = Directory.GetFiles(dir, "*.nuspec");
        if (nuspecs.Length != 1) Die($"expected one nuspec in the folder of {id} {version}, found {nuspecs.Length}");
        var meta = XDocument.Load(nuspecs[0]).Descendants().First(element => element.Name.LocalName == "metadata");
        string? Field(string name) => meta.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value.Trim() is { Length: > 0 } value ? value : null;

        var license = meta.Elements().FirstOrDefault(element => element.Name.LocalName == "license");
        var declared = license?.Value.Trim();
        if (declared is null) Die($"{id} {version} declares no license in its nuspec");
        var byFile = license!.Attribute("type")?.Value == "file";

        var files = new DirectoryInfo(dir).EnumerateFiles()
            .Where(file => LicenseCatalog.Stems.Contains(Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant()))
            .ToList();
        // a license named by file is that file, whatever it is called
        if (byFile && !files.Any(file => file.Name.Equals(declared, StringComparison.OrdinalIgnoreCase))
            && File.Exists(Path.Combine(dir, declared!)))
            files.Add(new FileInfo(Path.Combine(dir, declared!)));
        if (!byFile && !LicenseCatalog.Texts.ContainsKey(declared!) && files.Count == 0)
            Die($"{id} {version} is licensed under {declared} and carries no license file: add the license text to the packager");

        return new Component(id, version,
            byFile ? $"see {declared} below" : declared!,
            Field("copyright") ?? $"Copyright (c) {Field("authors") ?? id}",
            files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .Select(file => (file.Name, File.ReadAllText(file.FullName).Replace("\r\n", "\n", StringComparison.Ordinal)))
                .ToList());
    }

    var components = target.EnumerateObject()
        .Where(entry => entry.Value.TryGetProperty("type", out var type) && type.GetString() == "package" && Ships(entry.Value))
        .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
        .Select(entry =>
        {
            var slash = entry.Name.IndexOf('/');
            return ReadPackage(entry.Name[..slash], entry.Name[(slash + 1)..],
                Path.Combine(cache, libraries.GetProperty(entry.Name).GetProperty("path").GetString()!));
        })
        .ToList();

    // The runtime pack behind a self-contained publish follows the SDK's known-framework table
    // for the base framework of the target (the csproj pins no runtime version). It is absent
    // from the dependency graph, but it sits in the NuGet cache like any other package.
    Component? runtime = null;
    if (selfContained)
    {
        var id = $"Microsoft.NETCore.App.Runtime.{rid}";
        using var known = JsonDocument.Parse(Run("msbuild", proj, "-getItem:KnownFrameworkReference", $"-p:TargetFramework={tfm}"));
        var framework = known.RootElement.GetProperty("Items").GetProperty("KnownFrameworkReference").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("Identity").GetString() == "Microsoft.NETCore.App"
                && item.GetProperty("TargetFramework").GetString() == tfm.Split('-')[0]);
        if (framework.ValueKind == JsonValueKind.Undefined)
            Die($"the SDK lists no .NET runtime for {tfm}: the self-contained artifact cannot name its runtime pack");
        var packVersion = framework.GetProperty("LatestRuntimeFrameworkVersion").GetString()!;
        runtime = ReadPackage(id, packVersion, Path.Combine(cache, id.ToLowerInvariant(), packVersion));
    }
    IEnumerable<Component> all() => runtime is null ? components : components.Append(runtime);

    var text = new StringBuilder();
    void Line(string line = "") => text.Append(line).Append('\n');
    void Section(string title)
    {
        Line();
        Line(title);
        Line(new string('-', title.Length));
    }
    // a catalog text takes the checkout's line endings; the file ships LF from every host
    void Catalog(string expression, string copyright)
    {
        foreach (var line in LicenseCatalog.Texts[expression].Replace("\r\n", "\n", StringComparison.Ordinal).Replace("{0}", copyright).Split('\n'))
            Line(line);
    }
    // the nuspec copyright is printed as written; a bare holder name gets the word in front of it
    string Notice(string copyright) => copyright.StartsWith("Copyright", StringComparison.OrdinalIgnoreCase)
        || copyright.StartsWith("(c)", StringComparison.OrdinalIgnoreCase) || copyright.StartsWith("©") ? copyright : $"Copyright {copyright}";
    void Describe(Component component, string indent)
    {
        Line();
        Line($"{indent}{component.Id} {component.Version}");
        Line($"{indent}  License: {component.License}");
        Line($"{indent}  {Notice(component.Copyright)}");
        foreach (var (file, _) in component.Files) Line($"{indent}  {file} is reproduced in the last section");
    }

    Line("Third-party notices for launcher-board");
    Line("=====================================");
    Line();
    Line("launcher-board is distributed under the MIT License; see the LICENSE file next to this one.");
    Line("The components below ship inside it under their own licenses: their copyright notices come");
    Line("first, then the license texts, then the license and notice files that individual packages");
    Line("carry inside themselves, reproduced verbatim.");

    Section("Components");
    foreach (var component in components) Describe(component, "");
    if (runtime is not null)
    {
        Line();
        Line("Bundled .NET runtime (this artifact is self-contained):");
        Describe(runtime, "  ");
    }

    Section("License texts");
    if (all().Any(component => component.License == "MIT"))
    {
        Line();
        Line("The MIT License. The copyright notice of each component listed under MIT is given with");
        Line("that component above.");
        Catalog("MIT", "");
    }
    foreach (var component in all().Where(component => component.License != "MIT" && LicenseCatalog.Texts.ContainsKey(component.License)))
    {
        Line();
        Line($"{component.License} — {component.Id} {component.Version}");
        Catalog(component.License, Notice(component.Copyright));
    }

    var reproduced = all().SelectMany(component => component.Files.Select(file => (component, file))).ToList();
    if (reproduced.Count == 0) return text.ToString();
    Section("License and notice files shipped by the packages");
    foreach (var (component, (name, content)) in reproduced)
    {
        Line();
        Line($"--- {component.Id} {component.Version}: {name} ---");
        foreach (var line in content.Split('\n')) Line(line);
    }
    return text.ToString();
}

// The license texts this packager can print. A text holding {0} carries its copyright line
// inside and is printed once per component; the others are printed once for all of their
// components, whose copyright notices stand with the component. A new expression in the
// dependency graph stops the pack (see Notices) until its text is added here.
static class LicenseCatalog
{
    public static readonly string[] Stems = ["license", "licence", "notice", "third-party-notices", "third_party_notices", "thirdpartynotices"];

    public static readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal)
    {
        ["MIT"] = """
            Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

            The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

            THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
            """,

        ["BSD-2-Clause"] = """
            {0}

            Redistribution and use in source and binary forms, with or without modification, are permitted provided that the following conditions are met:

            1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following disclaimer.

            2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following disclaimer in the documentation and/or other materials provided with the distribution.

            3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products derived from this software without specific prior written permission.

            THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
            """,
    };
}

record Component(string Id, string Version, string License, string Copyright, List<(string File, string Text)> Files);
