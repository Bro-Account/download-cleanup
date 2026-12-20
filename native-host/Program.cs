using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;


namespace DownloadCleanup.Host;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task Main(string[] args)
    {
        // Browsers launch native messaging hosts with command-line
        // arguments (the extension origin and --parent-window=0). Those
        // must reach the browser loop below, so only explicit maintenance
        // verbs may switch to installer mode.
        if (args.Length > 0 && InstallerMode.IsInstallerCommand(args[0]))
        {
            try
            {
                InstallerMode.Run(args);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"Install/uninstall failed: {exception.Message}"
                );
                Environment.ExitCode = 1;
            }

            return;
        }

        if (!Console.IsInputRedirected)
        {
            // Started manually (for example by double-click) instead of by
            // a browser: native messaging always pipes standard input.
            PrintInteractiveHelp();
            return;
        }

        try
        {
            // Ensure the configuration directory and default configuration exist
            // even when the executable is started manually.
            AppConfig.Load();

            while (true)
            {
                using var request = await NativeMessageProtocol.ReadAsync();

                if (request is null)
                {
                    return;
                }

                object response;

                try
                {
                    response = HandleRequest(request.RootElement);
                }
                catch (Exception exception)
                {
                    response = new
                    {
                        ok = false,
                        error = exception.Message
                    };
                }

                await NativeMessageProtocol.WriteAsync(response);
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
        }
    }

    private static void PrintInteractiveHelp()
    {
        var executableName = Path.GetFileName(
            Environment.ProcessPath ?? $"{InstallerMode.HostExecutableName}");

        Console.WriteLine("Download Cleanup native helper");
        Console.WriteLine();
        Console.WriteLine("This executable is normally started automatically by the");
        Console.WriteLine("browser. To set up Download Cleanup on this computer, run:");
        Console.WriteLine();
        Console.WriteLine($"  {executableName} install");
        Console.WriteLine();
        Console.WriteLine("To remove it again, run:");
        Console.WriteLine();
        Console.WriteLine($"  {executableName} uninstall");
        Console.WriteLine();
        Console.WriteLine("Press Enter to close this window.");
        Console.ReadLine();
    }

    private static object HandleRequest(JsonElement request)
    {
        var type = request.GetProperty("type").GetString();

        return type switch
        {
            "scanCompletedDownload" => ScanCompletedDownload(request),
            "deleteFile" => DeleteFile(request),
            "replaceStableName" => ReplaceStableName(request),
            "openFile" => OpenFile(request),
            "checkPaths" => CheckPaths(request),
            _ => new
            {
                ok = false,
                error = $"Unknown request type: {type}"
            }
        };
    }

    private static object ScanCompletedDownload(JsonElement request)
    {
        var config = AppConfig.Load();
        var managedDirectories = GetManagedDirectories(request, config);

        var downloadedPath = request.GetProperty("path").GetString()
            ?? throw new InvalidOperationException("Missing download path.");

        downloadedPath = Path.GetFullPath(downloadedPath);

        if (!File.Exists(downloadedPath))
        {
            return new
            {
                ok = false,
                error = "The completed download no longer exists."
            };
        }

        var managedRootDirectory = ManagedDirectoryLocator.Find(
            downloadedPath,
            managedDirectories
        );

        if (managedRootDirectory is null)
        {
            return new
            {
                ok = true,
                card = (object?)null
            };
        }

        var downloadDirectory = GetDownloadDirectory(downloadedPath);

        var versionedRules = GetApplicableVersionedRules(
            request,
            downloadDirectory
        );

        var archiveSettings = GetArchiveSettings(request);

        // Archive extraction runs before filename matching: a completed
        // archive that contains a single installer is unpacked, renamed,
        // time-stamped, and deleted before the matching below runs against
        // the extracted installer.
        if (archiveSettings.Enabled)
        {
            var extraction = ArchiveExtractor.TryExtractSingleInstaller(
                downloadedPath,
                archiveSettings
            );

            if (extraction.Outcome == ArchiveOutcome.Extracted)
            {
                AuditLogger.Write(
                    $"extracted | {extraction.ExtractedPath} | archive={downloadedPath}"
                );

                return new
                {
                    ok = true,
                    card = BuildScanCard(
                        extraction.ExtractedPath!,
                        versionedRules,
                        extractedFrom: downloadedPath
                    )
                };
            }

            if (extraction.Outcome == ArchiveOutcome.Failed)
            {
                return new
                {
                    ok = true,
                    card = new
                    {
                        kind = "archiveError",
                        downloadedPath,
                        downloadedSizeBytes = new FileInfo(downloadedPath).Length,
                        managedDirectory = GetDownloadDirectory(downloadedPath),
                        error = extraction.Error
                    }
                };
            }

            // Outcome.Skipped: the file is either not a supported archive or
            // does not contain a single installer. Normal matching continues.
        }

        // Rule-based extraction is independent from the single-installer
        // mechanism above: an explicit rule names archives whose complete
        // contents should be unpacked into the download folder.
        if (archiveSettings.RuleExtractionEnabled)
        {
            var archiveRules = GetApplicableArchiveRules(
                request,
                downloadDirectory
            );

            if (archiveRules.Count > 0)
            {
                var extraction = ArchiveExtractor.TryExtractByRules(
                    downloadedPath,
                    archiveRules
                );

                if (extraction.Outcome == ArchiveOutcome.Extracted)
                {
                    AuditLogger.Write(
                        $"extracted-all | {string.Join(", ", extraction.ExtractedItems!)} | archive={downloadedPath}"
                    );

                    return new
                    {
                        ok = true,
                        card = (object?)null
                    };
                }

                if (extraction.Outcome == ArchiveOutcome.Failed)
                {
                    return new
                    {
                        ok = true,
                        card = new
                        {
                            kind = "archiveError",
                            downloadedPath,
                            downloadedSizeBytes =
                                new FileInfo(downloadedPath).Length,
                            managedDirectory = downloadDirectory,
                            error = extraction.Error
                        }
                    };
                }
            }
        }

        return new
        {
            ok = true,
            card = BuildScanCard(downloadedPath, versionedRules)
        };
    }

    private static object? BuildScanCard(
        string filePath,
        List<VersionedExactRule> versionedRules,
        string? extractedFrom = null
    )
    {
        var downloadDirectory = GetDownloadDirectory(filePath);

        var ruleBasedVersionedCard =
            DownloadMatcher.TryBuildRuleBasedVersionedCard(
                filePath,
                downloadDirectory,
                versionedRules
            );

        if (ruleBasedVersionedCard is not null)
        {
            return WithExtraField(
                ruleBasedVersionedCard,
                "extractedFrom",
                extractedFrom
            );
        }

        var versionedCard = DownloadMatcher.TryBuildVersionedCard(
            filePath,
            downloadDirectory
        );

        if (versionedCard is not null)
        {
            return WithExtraField(
                versionedCard,
                "extractedFrom",
                extractedFrom
            );
        }

        var stableNameCard = DownloadMatcher.TryBuildStableNameCard(
            filePath,
            downloadDirectory
        );

        return WithExtraField(
            stableNameCard,
            "extractedFrom",
            extractedFrom
        );
    }

    private static string GetDownloadDirectory(string filePath)
    {
        return Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException(
                "The file does not have a parent directory."
            );
    }

    private static List<ManagedDirectory> GetManagedDirectories(
        JsonElement request,
        AppConfig config
    )
    {
        if (!request.TryGetProperty(
                "managedDirectories",
                out var directoriesElement
            ) ||
            directoriesElement.ValueKind != JsonValueKind.Array)
        {
            // Fallback for requests without an extension-provided list:
            // the helper's own configuration file remains authoritative.
            return config.ManagedDirectories
                .Select(directory => new ManagedDirectory(directory, true))
                .ToList();
        }

        var directories = new List<ManagedDirectory>();

        foreach (var directoryElement in directoriesElement.EnumerateArray())
        {
            string? directory;
            var includeSubdirectories = true;

            if (directoryElement.ValueKind == JsonValueKind.String)
            {
                // Plain strings are accepted for compatibility.
                directory = directoryElement.GetString();
            }
            else if (directoryElement.ValueKind == JsonValueKind.Object &&
                directoryElement.TryGetProperty(
                    "path",
                    out var pathElement) &&
                pathElement.ValueKind == JsonValueKind.String)
            {
                directory = pathElement.GetString();

                if (directoryElement.TryGetProperty(
                        "includeSubdirectories",
                        out var subdirectoriesElement) &&
                    subdirectoriesElement.ValueKind == JsonValueKind.False)
                {
                    includeSubdirectories = false;
                }
            }
            else
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                directory = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(directory)
                );
            }
            catch
            {
                continue;
            }

            directories.Add(
                new ManagedDirectory(directory, includeSubdirectories)
            );
        }

        // An explicitly sent list, including an empty one, replaces the
        // configuration file fallback entirely.
        return directories;
    }

    private static ArchiveSettings GetArchiveSettings(JsonElement request)
    {
        return new ArchiveSettings(
            Enabled: IsTrue(request, "archiveExtraction"),
            Lenient: IsTrue(request, "archiveLenient"),
            Allow7Zip: IsTrue(request, "archiveAllow7Zip"),
            AllowSubfolders: IsTrue(request, "archiveAllowSubfolders"),
            RuleExtractionEnabled: IsTrue(request, "archiveRuleExtraction")
        );
    }

    private static bool IsTrue(JsonElement request, string propertyName)
    {
        return request.TryGetProperty(propertyName, out var element) &&
            element.ValueKind == JsonValueKind.True;
    }

    private static object? WithExtraField(
        object? card,
        string fieldName,
        string? value
    )
    {
        if (card is null || value is null)
        {
            return card;
        }

        var element = JsonSerializer.SerializeToElement(card, JsonOptions);
        var fields = new Dictionary<string, object?>();

        foreach (var property in element.EnumerateObject())
        {
            fields[property.Name] =
                property.Value.ValueKind == JsonValueKind.Null
                    ? null
                    : property.Value.Clone();
        }

        fields[fieldName] = value;

        return fields;
    }

    private static List<VersionedExactRule> GetApplicableVersionedRules(
        JsonElement request,
        string downloadDirectory
    )
    {
        var rules = new List<VersionedExactRule>();

        if (!request.TryGetProperty("versionedRules", out var rulesElement) ||
            rulesElement.ValueKind != JsonValueKind.Array)
        {
            return rules;
        }

        foreach (var ruleElement in rulesElement.EnumerateArray())
        {
            if (!ruleElement.TryGetProperty(
                    "managedDirectory",
                    out var managedDirectoryElement
                ) ||
                !ruleElement.TryGetProperty("pattern", out var patternElement))
            {
                continue;
            }

            var ruleDirectory = managedDirectoryElement.GetString();
            var pattern = patternElement.GetString();

            if (string.IsNullOrWhiteSpace(ruleDirectory) ||
                string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            try
            {
                ruleDirectory = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(ruleDirectory)
                );
            }
            catch
            {
                continue;
            }

            // A rule can apply only to the download's actual directory, not merely
            // to a sibling folder or another location below the same managed root.
            if (!string.Equals(
                    ruleDirectory,
                    downloadDirectory,
                    AppPlatform.PathComparison))
            {
                continue;
            }

            rules.Add(
                new VersionedExactRule(pattern)
            );
        }

        return rules;
    }

    private static List<ArchiveRule> GetApplicableArchiveRules(
        JsonElement request,
        string downloadDirectory
    )
    {
        var rules = new List<ArchiveRule>();

        if (!request.TryGetProperty("archiveRules", out var rulesElement) ||
            rulesElement.ValueKind != JsonValueKind.Array)
        {
            return rules;
        }

        foreach (var ruleElement in rulesElement.EnumerateArray())
        {
            if (!ruleElement.TryGetProperty(
                    "managedDirectory",
                    out var managedDirectoryElement
                ) ||
                !ruleElement.TryGetProperty("pattern", out var patternElement))
            {
                continue;
            }

            var ruleDirectory = managedDirectoryElement.GetString();
            var pattern = patternElement.GetString();

            if (string.IsNullOrWhiteSpace(ruleDirectory) ||
                string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            try
            {
                ruleDirectory = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(ruleDirectory)
                );
            }
            catch
            {
                continue;
            }

            if (!string.Equals(
                    ruleDirectory,
                    downloadDirectory,
                    AppPlatform.PathComparison))
            {
                continue;
            }

            var replaceExisting =
                ruleElement.TryGetProperty(
                    "replaceExisting",
                    out var replaceElement
                ) &&
                replaceElement.ValueKind == JsonValueKind.True;

            rules.Add(new ArchiveRule(pattern, replaceExisting));
        }

        return rules;
    }

    private static object CheckPaths(JsonElement request)
    {
        var paths = new List<string>();

        if (request.TryGetProperty("paths", out var pathsElement) &&
            pathsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var pathElement in pathsElement.EnumerateArray())
            {
                var path = pathElement.GetString();

                if (!string.IsNullOrWhiteSpace(path))
                {
                    paths.Add(path);
                }
            }
        }

        return new
        {
            ok = true,
            results = paths.Select(path => new
            {
                path,
                exists = IsExistingDirectory(path)
            }).ToList()
        };
    }

    private static bool IsExistingDirectory(string path)
    {
        try
        {
            return Directory.Exists(Path.GetFullPath(path));
        }
        catch
        {
            return false;
        }
    }

    private static object DeleteFile(JsonElement request)
    {
        var config = AppConfig.Load();
        var managedDirectories = GetManagedDirectories(request, config);

        var path = request.GetProperty("path").GetString()
            ?? throw new InvalidOperationException("Missing path.");

        path = Path.GetFullPath(path);

        EnsureManagedRegularFile(managedDirectories, path);

        File.Delete(path);
        AuditLogger.Write($"deleted | {path}");

        return new
        {
            ok = true
        };
    }

    private static object ReplaceStableName(JsonElement request)
    {
        var config = AppConfig.Load();
        var managedDirectories = GetManagedDirectories(request, config);

        var newPath = request.GetProperty("newPath").GetString()
            ?? throw new InvalidOperationException("Missing newPath.");

        var canonicalPath = request.GetProperty("canonicalPath").GetString()
            ?? throw new InvalidOperationException("Missing canonicalPath.");

        newPath = Path.GetFullPath(newPath);
        canonicalPath = Path.GetFullPath(canonicalPath);

        EnsureManagedRegularFile(managedDirectories, newPath);

        var newDirectory = Path.GetDirectoryName(newPath)
            ?? throw new InvalidOperationException("New file has no directory.");

        var canonicalDirectory = Path.GetDirectoryName(canonicalPath)
            ?? throw new InvalidOperationException("Canonical file has no directory.");

        if (!string.Equals(
            newDirectory,
            canonicalDirectory,
            AppPlatform.PathComparison))
        {
            throw new InvalidOperationException(
                "Replacement target must be in the same directory as the new download."
            );
        }

        if (ManagedDirectoryLocator.Find(canonicalPath, managedDirectories) is null)
        {
            throw new InvalidOperationException(
                "Replacement target is outside configured managed directories."
            );
        }

        if (!File.Exists(canonicalPath))
        {
            throw new InvalidOperationException(
                "The existing canonical file no longer exists."
            );
        }

        // The new file has already completed. This replaces the old file
        // without sending either file to Recycle Bin.
        File.Move(newPath, canonicalPath, overwrite: true);

        AuditLogger.Write($"replaced | {canonicalPath} | source={newPath}");

        return new
        {
            ok = true
        };
    }

    private static object OpenFile(JsonElement request)
    {
        var config = AppConfig.Load();
        var managedDirectories = GetManagedDirectories(request, config);

        var path = request.GetProperty("path").GetString()
            ?? throw new InvalidOperationException("Missing path.");

        path = Path.GetFullPath(path);

        EnsureManagedRegularFile(managedDirectories, path);

        AppPlatform.OpenInShell(path);

        AuditLogger.Write($"opened | {path}");

        return new
        {
            ok = true
        };
    }

    private static void EnsureManagedRegularFile(
        IReadOnlyList<ManagedDirectory> managedDirectories,
        string path)
    {
        if (ManagedDirectoryLocator.Find(path, managedDirectories) is null)
        {
            throw new InvalidOperationException(
                "Requested file is outside configured managed directories."
            );
        }

        if (!File.Exists(path))
        {
            throw new InvalidOperationException("Requested file no longer exists.");
        }

        var attributes = File.GetAttributes(path);

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            throw new InvalidOperationException(
                "The requested path is a directory, not a file."
            );
        }
    }
}

internal sealed record VersionedExactRule(string Pattern);

internal sealed record ManagedDirectory(
    string Path,
    bool IncludeSubdirectories
);

internal static class ManagedDirectoryLocator
{
    public static string? Find(
        string path,
        IReadOnlyList<ManagedDirectory> directories)
    {
        var normalizedPath = Path.GetFullPath(path);

        // The most specific matching folder wins entirely: a nested entry
        // overrides broader entries for everything below it, including
        // denying files they would otherwise manage.
        var best = directories
            .Select(directory => new
            {
                Setting = directory,
                Root = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(directory.Path)
                )
            })
            .Where(candidate => normalizedPath.StartsWith(
                candidate.Root.EndsWith(Path.DirectorySeparatorChar)
                    ? candidate.Root
                    : candidate.Root + Path.DirectorySeparatorChar,
                AppPlatform.PathComparison))
            .OrderByDescending(candidate => candidate.Root.Length)
            .FirstOrDefault();

        if (best is null)
        {
            return null;
        }

        if (best.Setting.IncludeSubdirectories)
        {
            return best.Root;
        }

        // Without subdirectories, only files directly inside the
        // configured folder are managed.
        var parentDirectory = Path.GetDirectoryName(normalizedPath);

        return string.Equals(
            parentDirectory,
            best.Root,
            AppPlatform.PathComparison)
            ? best.Root
            : null;
    }
}

internal static class DownloadMatcher
{
    private static readonly Regex SegmentedNumericVersionRegex =
        new(
            @"(?<!\d)(?<!x)(?<!arm)(?<version>\d+(?:[._-]\d+)+)(?!\d)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );
    // For filenames such as Git-2.56.0-64-bit.exe, the architecture is
    // literal filename structure, not the final numeric version segment.
    private static readonly Regex VersionBeforeBitArchitectureRegex =
        new(
            @"(?<!\d)(?<!x)(?<!arm)(?<version>\d+(?:[._-]\d+)+)(?=-(?:32|64)-bit(?:\.|$))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );

    private static readonly Regex BitArchitectureRegex =
        new(
            @"(?<![A-Za-z0-9])(?<architecture>32|64)-bit(?=\.|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );

    private static readonly Regex CompactNumericVersionRegex =
        new(
            @"(?<!\d)(?<!x)(?<!arm)(?<version>\d{2,})(?!\d)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );

    private static readonly Regex MixedAlphaNumericVersionRegex =
        new(
            @"(?<![A-Za-z0-9])(?<version>\d+[A-Za-z]+\d+|[A-Z]{1,4}\d+)(?![A-Za-z0-9])",
            RegexOptions.Compiled
        );

    private static readonly Regex AlphaNumericPartRegex =
        new(
            @"[A-Za-z]+|\d+",
            RegexOptions.Compiled
        );

    private static readonly Regex PatternPlaceholderRegex =
        new(
            @"<(version|variable)>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );

    private static readonly Regex AdjacentPlaceholderRegex =
        new(
            @"<(?:version|variable)><(?:version|variable)>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase
        );

    private sealed record ManualPatternSignature(
        Regex FilenameRegex,
        string DownloadedVersion,
        VersionKind VersionKind
    );

    private enum VersionKind
    {
        SegmentedNumeric,
        MixedAlphaNumeric,
        CompactNumeric
    }

    private sealed record VersionSignature(
        string Prefix,
        string Version,
        string Suffix,
        VersionKind Kind,
        int Priority
    );

    public static object? TryBuildRuleBasedVersionedCard(
        string downloadedPath,
        string managedDirectory,
        IReadOnlyList<VersionedExactRule> rules
    )
    {
        var filename = Path.GetFileName(downloadedPath);
        var downloadedSizeBytes = new FileInfo(downloadedPath).Length;

        foreach (var rule in rules)
        {
            if (!TryCreateManualPatternSignature(
                    rule.Pattern,
                    filename,
                    out var signature))
            {
                continue;
            }

            var candidates = FindOlderRuleMatches(
                downloadedPath,
                managedDirectory,
                signature
            );

            if (candidates.Count == 0)
            {
                continue;
            }

            return new
            {
                kind = "versioned",
                downloadedPath,
                downloadedSizeBytes,
                managedDirectory,
                pattern = rule.Pattern,
                candidates
            };
        }

        return null;
    }

    public static ArchiveRule? FindMatchingArchiveRule(
        string archivePath,
        IReadOnlyList<ArchiveRule> rules
    )
    {
        var filename = Path.GetFileName(archivePath);

        foreach (var rule in rules)
        {
            // Reuse the cleanup-rule validation: <version> must capture a
            // version-like value, while <variable> accepts any text.
            if (TryCreateManualPatternSignature(rule.Pattern, filename, out _))
            {
                return rule;
            }
        }

        return null;
    }

    private static bool TryCreateManualPatternSignature(
        string pattern,
        string downloadedFilename,
        out ManualPatternSignature signature
    )
    {
        signature = default!;

        if (string.IsNullOrWhiteSpace(pattern) ||
            pattern.Contains(Path.DirectorySeparatorChar) ||
            pattern.Contains(Path.AltDirectorySeparatorChar) ||
            AdjacentPlaceholderRegex.IsMatch(pattern))
        {
            return false;
        }

        var placeholders = PatternPlaceholderRegex.Matches(pattern);

        if (placeholders.Count(
                match => string.Equals(
                    match.Groups[1].Value,
                    "version",
                    StringComparison.OrdinalIgnoreCase
                )
            ) != 1)
        {
            return false;
        }

        var literalText = PatternPlaceholderRegex.Replace(pattern, string.Empty);

        if (literalText.Contains('<') ||
            literalText.Contains('>') ||
            literalText.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            string.IsNullOrEmpty(Path.GetExtension(pattern)))
        {
            return false;
        }

        var regexBuilder = new StringBuilder(@"\A");
        var position = 0;

        foreach (Match placeholder in placeholders)
        {
            regexBuilder.Append(
                Regex.Escape(
                    pattern[position..placeholder.Index]
                )
            );

            var placeholderName = placeholder.Groups[1].Value;

            if (string.Equals(
                    placeholderName,
                    "version",
                    StringComparison.OrdinalIgnoreCase))
            {
                regexBuilder.Append(@"(?<version>.+?)");
            }
            else
            {
                regexBuilder.Append(@"(?:.+?)");
            }

            position = placeholder.Index + placeholder.Length;
        }

        regexBuilder.Append(
            Regex.Escape(pattern[position..])
        );

        regexBuilder.Append(@"\z");

        Regex filenameRegex;

        try
        {
            filenameRegex = new Regex(
                regexBuilder.ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            );
        }
        catch
        {
            return false;
        }

        var downloadedMatch = filenameRegex.Match(downloadedFilename);

        if (!downloadedMatch.Success)
        {
            return false;
        }

        var versionGroup = downloadedMatch.Groups["version"];
        var architectureMatch = BitArchitectureRegex.Match(downloadedFilename);

        if (architectureMatch.Success)
        {
            var architectureDigits =
                architectureMatch.Groups["architecture"];

            var versionEnd = versionGroup.Index + versionGroup.Length;

            if (versionGroup.Index <= architectureDigits.Index &&
                versionEnd > architectureDigits.Index)
            {
                // For example, reject Git-<version>-bit.exe when <version>
                // would capture "2.56.0-64".
                return false;
            }
        }

        var downloadedVersion = versionGroup.Value;

        if (!TryGetVersionKind(downloadedVersion, out var versionKind))
        {
            return false;
        }

        signature = new ManualPatternSignature(
            filenameRegex,
            downloadedVersion,
            versionKind
        );

        return true;
    }

    private static List<object> FindOlderRuleMatches(
        string downloadedPath,
        string managedDirectory,
        ManualPatternSignature signature
    )
    {
        var candidates = new List<object>();

        foreach (var candidatePath in Directory.EnumerateFiles(managedDirectory))
        {
            if (string.Equals(
                    candidatePath,
                    downloadedPath,
                    AppPlatform.PathComparison))
            {
                continue;
            }

            var candidateName = Path.GetFileName(candidatePath);

            if (!HasSameBitArchitecture(
                    Path.GetFileName(downloadedPath),
                    candidateName))
            {
                continue;
            }

            var candidateMatch = signature.FilenameRegex.Match(candidateName);

            if (!candidateMatch.Success)
            {
                continue;
            }

            var candidateVersion = candidateMatch.Groups["version"].Value;

            if (!IsValidVersion(candidateVersion, signature.VersionKind))
            {
                continue;
            }

            if (!IsOlderVersion(
                    candidateVersion,
                    signature.DownloadedVersion,
                    signature.VersionKind))
            {
                continue;
            }

            candidates.Add(new
            {
                path = candidatePath,
                version = candidateVersion,
                sizeBytes = new FileInfo(candidatePath).Length,
                status = "ready"
            });
        }

        return candidates;
    }

    private static bool TryGetVersionKind(
        string version,
        out VersionKind versionKind
    )
    {
        if (IsValidVersion(version, VersionKind.SegmentedNumeric))
        {
            versionKind = VersionKind.SegmentedNumeric;
            return true;
        }

        if (IsValidVersion(version, VersionKind.MixedAlphaNumeric))
        {
            versionKind = VersionKind.MixedAlphaNumeric;
            return true;
        }

        if (IsValidVersion(version, VersionKind.CompactNumeric))
        {
            versionKind = VersionKind.CompactNumeric;
            return true;
        }

        versionKind = default;
        return false;
    }

    public static object? TryBuildVersionedCard(
        string downloadedPath,
        string managedDirectory)
    {
        var filename = Path.GetFileName(downloadedPath);
        var downloadedSizeBytes = new FileInfo(downloadedPath).Length;

        var signatures = GetVersionSignatures(filename)
            .OrderByDescending(signature => signature.Priority)
            .ThenByDescending(
                signature => signature.Prefix.Length + signature.Suffix.Length
            )
            .ThenByDescending(signature => signature.Version.Length)
            .ToList();

        foreach (var signature in signatures)
        {
            var candidates = FindOlderExactMatches(
                downloadedPath,
                managedDirectory,
                signature
            );

            if (candidates.Count == 0)
            {
                continue;
            }

            return new
            {
                kind = "versioned",
                downloadedPath,
                downloadedSizeBytes,
                managedDirectory,
                pattern = $"{signature.Prefix}<version>{signature.Suffix}",
                candidates
            };
        }

        return null;
    }

    public static object? TryBuildStableNameCard(
        string downloadedPath,
        string managedDirectory)
    {
        var filename = Path.GetFileName(downloadedPath);
        var downloadedSizeBytes = new FileInfo(downloadedPath).Length;
        var match = ChromeCollisionRegex.Match(filename);

        if (!match.Success)
        {
            return null;
        }

        var canonicalFilename =
            match.Groups["base"].Value +
            match.Groups["extension"].Value;

        var canonicalPath = Path.Combine(managedDirectory, canonicalFilename);

        if (!File.Exists(canonicalPath))
        {
            return null;
        }

        return new
        {
            kind = "stableNameReplacement",
            downloadedPath,
            downloadedSizeBytes,
            canonicalPath,
            canonicalSizeBytes = new FileInfo(canonicalPath).Length,
            managedDirectory
        };
    }

    private static readonly Regex ChromeCollisionRegex =
        new(
            @"^(?<base>.+) \((?<number>[1-9]\d*)\)(?<extension>\.[^\\/]*)?$",
            RegexOptions.Compiled
        );

    private static List<object> FindOlderExactMatches(
        string downloadedPath,
        string managedDirectory,
        VersionSignature signature)
    {
        var candidates = new List<object>();

        foreach (var candidatePath in Directory.EnumerateFiles(managedDirectory))
        {
            if (string.Equals(
                candidatePath,
                downloadedPath,
                AppPlatform.PathComparison))
            {
                continue;
            }

            var candidateName = Path.GetFileName(candidatePath);

            if (!HasSameBitArchitecture(
                    Path.GetFileName(downloadedPath),
                    candidateName))
            {
                continue;
            }

            if (!candidateName.StartsWith(
                signature.Prefix,
                AppPlatform.PathComparison))
            {
                continue;
            }

            if (!candidateName.EndsWith(
                signature.Suffix,
                AppPlatform.PathComparison))
            {
                continue;
            }

            var middleLength =
                candidateName.Length -
                signature.Prefix.Length -
                signature.Suffix.Length;

            if (middleLength <= 0)
            {
                continue;
            }

            var candidateVersion = candidateName.Substring(
                signature.Prefix.Length,
                middleLength
            );

            if (!IsValidVersion(candidateVersion, signature.Kind))
            {
                continue;
            }

            if (!IsOlderVersion(
                candidateVersion,
                signature.Version,
                signature.Kind))
            {
                continue;
            }

            candidates.Add(new
            {
                path = candidatePath,
                version = candidateVersion,
                sizeBytes = new FileInfo(candidatePath).Length,
                status = "ready"
            });
        }

        return candidates;
    }

    private static bool HasSameBitArchitecture(
        string downloadedFilename,
        string candidateFilename
    )
    {
        var downloadedArchitecture =
            BitArchitectureRegex.Match(downloadedFilename);

        var candidateArchitecture =
            BitArchitectureRegex.Match(candidateFilename);

        // If either filename identifies an architecture this way, both must
        // identify one, and the architecture values must be identical.
        if (downloadedArchitecture.Success != candidateArchitecture.Success)
        {
            return false;
        }

        return !downloadedArchitecture.Success ||
            string.Equals(
                downloadedArchitecture.Groups["architecture"].Value,
                candidateArchitecture.Groups["architecture"].Value,
                StringComparison.OrdinalIgnoreCase
            );
    }

    private static List<VersionSignature> GetVersionSignatures(string filename)
    {
        var signatures = new List<VersionSignature>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        
        AddSignatures(
            signatures,
            seen,
            filename,
            VersionBeforeBitArchitectureRegex,
            VersionKind.SegmentedNumeric,
            priority: 400
        );

        AddSignatures(
            signatures,
            seen,
            filename,
            SegmentedNumericVersionRegex,
            VersionKind.SegmentedNumeric,
            priority: 300
        );

        AddSignatures(
            signatures,
            seen,
            filename,
            MixedAlphaNumericVersionRegex,
            VersionKind.MixedAlphaNumeric,
            priority: 200
        );

        AddSignatures(
            signatures,
            seen,
            filename,
            CompactNumericVersionRegex,
            VersionKind.CompactNumeric,
            priority: 100
        );

        return signatures;
    }

    private static void AddSignatures(
        List<VersionSignature> signatures,
        HashSet<string> seen,
        string filename,
        Regex regex,
        VersionKind kind,
        int priority)
    {
        foreach (Match match in regex.Matches(filename))
        {
            var architectureMatch = BitArchitectureRegex.Match(filename);

            if (architectureMatch.Success)
            {
                var architectureDigits =
                    architectureMatch.Groups["architecture"];

                var matchEnd = match.Index + match.Length;

                if (match.Index <= architectureDigits.Index &&
                    matchEnd > architectureDigits.Index)
                {
                    // Never interpret the 32 or 64 in "-32-bit"/"-64-bit"
                    // as part of an automatically detected version.
                    continue;
                }
            }

            var version = match.Groups["version"].Value;

            if (string.IsNullOrWhiteSpace(version))
            {
                continue;
            }

            var prefix = filename[..match.Index];
            var suffix = filename[(match.Index + match.Length)..];

            var key = $"{kind}|{prefix}|{suffix}";

            if (!seen.Add(key))
            {
                continue;
            }

            signatures.Add(
                new VersionSignature(
                    prefix,
                    version,
                    suffix,
                    kind,
                    priority
                )
            );
        }
    }

    private static bool IsValidVersion(
        string version,
        VersionKind kind)
    {
        return kind switch
        {
            // Both numeric kinds share one shape: a segmented version can
            // have a single part (27), and a compact version can be written
            // with separators (22.3). The comparison below handles both.
            VersionKind.SegmentedNumeric or VersionKind.CompactNumeric =>
                Regex.IsMatch(version, @"^\d+(?:[._-]\d+)*$"),

            VersionKind.MixedAlphaNumeric =>
                Regex.IsMatch(
                    version,
                    @"^(?:\d+[A-Za-z]+\d+|[A-Z]{1,4}\d+)$"
                ),

            _ => false
        };
    }

    private static bool IsOlderVersion(
        string candidateVersion,
        string downloadedVersion,
        VersionKind kind)
    {
        try
        {
            var comparison = kind switch
            {
                VersionKind.SegmentedNumeric or VersionKind.CompactNumeric =>
                    CompareSegmentedNumericVersions(
                        candidateVersion,
                        downloadedVersion
                    ),

                VersionKind.MixedAlphaNumeric =>
                    CompareMixedAlphaNumericVersions(
                        candidateVersion,
                        downloadedVersion
                    ),

                _ => 0
            };

            return comparison < 0;
        }
        catch
        {
            return false;
        }
    }

    private static int CompareSegmentedNumericVersions(
        string left,
        string right)
    {
        var leftParts = left.Split(
            new[] { '.', '_', '-' },
            StringSplitOptions.RemoveEmptyEntries
        );

        var rightParts = right.Split(
            new[] { '.', '_', '-' },
            StringSplitOptions.RemoveEmptyEntries
        );

        var count = Math.Max(leftParts.Length, rightParts.Length);

        for (var index = 0; index < count; index++)
        {
            var leftValue = index < leftParts.Length
                ? BigInteger.Parse(leftParts[index])
                : BigInteger.Zero;

            var rightValue = index < rightParts.Length
                ? BigInteger.Parse(rightParts[index])
                : BigInteger.Zero;

            var comparison = leftValue.CompareTo(rightValue);

            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    private static int CompareMixedAlphaNumericVersions(
        string left,
        string right)
    {
        var leftParts = AlphaNumericPartRegex.Matches(left)
            .Select(match => match.Value)
            .ToList();

        var rightParts = AlphaNumericPartRegex.Matches(right)
            .Select(match => match.Value)
            .ToList();

        if (leftParts.Count != rightParts.Count)
        {
            return 1;
        }

        for (var index = 0; index < leftParts.Count; index++)
        {
            var leftPart = leftParts[index];
            var rightPart = rightParts[index];

            var leftIsNumber = char.IsDigit(leftPart[0]);
            var rightIsNumber = char.IsDigit(rightPart[0]);

            if (leftIsNumber != rightIsNumber)
            {
                return 1;
            }

            if (leftIsNumber)
            {
                var comparison = BigInteger.Parse(leftPart).CompareTo(
                    BigInteger.Parse(rightPart)
                );

                if (comparison != 0)
                {
                    return comparison;
                }

                continue;
            }

            if (!string.Equals(
                leftPart,
                rightPart,
                StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }

        return 0;
    }
}

internal enum ArchiveOutcome
{
    Extracted,
    Skipped,
    Failed
}

internal sealed record ArchiveSettings(
    bool Enabled,
    bool Lenient,
    bool Allow7Zip,
    bool AllowSubfolders,
    bool RuleExtractionEnabled
);

internal sealed record ArchiveRule(
    string Pattern,
    bool ReplaceExisting
);

internal sealed record ArchiveRuleExtractionResult(
    ArchiveOutcome Outcome,
    IReadOnlyList<string>? ExtractedItems = null,
    string? Error = null)
{
    public static ArchiveRuleExtractionResult Extracted(
        IReadOnlyList<string> items) =>
        new(ArchiveOutcome.Extracted, ExtractedItems: items);

    public static ArchiveRuleExtractionResult Skipped() =>
        new(ArchiveOutcome.Skipped);

    public static ArchiveRuleExtractionResult Failed(string error) =>
        new(ArchiveOutcome.Failed, Error: error);
}

internal sealed record ArchiveExtractionResult(
    ArchiveOutcome Outcome,
    string? ExtractedPath = null,
    string? Error = null)
{
    public static ArchiveExtractionResult Extracted(string path) =>
        new(ArchiveOutcome.Extracted, ExtractedPath: path);

    public static ArchiveExtractionResult Skipped() =>
        new(ArchiveOutcome.Skipped);

    public static ArchiveExtractionResult Failed(string error) =>
        new(ArchiveOutcome.Failed, Error: error);
}

internal sealed record ArchiveEntry(
    string Name,
    bool IsDirectory
);

/// <summary>
/// Extracts completed download archives that contain a single installer.
///
/// By default a qualifying archive must be flat: any folder structure
/// (directory entries or nested file paths) disqualifies it. The
/// ArchiveSettings.AllowSubfolders option additionally accepts archives
/// whose single installer sits inside folder entries. ZIP is handled
/// natively through System.IO.Compression; 7z and RAR archives require an
/// installed 7-Zip.
/// </summary>
internal static class ArchiveExtractor
{
    private static readonly string[] InstallerExtensions = [".exe", ".msi"];
    private static readonly string[] SevenZipExtensions = [".7z", ".rar"];

    private static readonly string[] SevenZipLocations =
    [
        @"C:\Program Files\7-Zip\7z.exe",
        @"C:\Program Files (x86)\7-Zip\7z.exe",
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "7-Zip",
            "7z.exe"
        )
    ];

    // The difference between the installer name and the archive name must be
    // version-like ("957", "_2026") for a rename to be considered. Purely
    // alphabetic differences are never bridged by a rename.
    private static readonly Regex VersionTailRegex =
        new(@"^[ ._\-+]*\d[\d ._\-+]*$", RegexOptions.Compiled);

    public static ArchiveExtractionResult TryExtractSingleInstaller(
        string archivePath,
        ArchiveSettings settings)
    {
        var extension = Path.GetExtension(archivePath)
            .ToLowerInvariant();

        var isZip = extension == ".zip";
        var isSevenZipArchive = SevenZipExtensions.Contains(extension);

        if (!isZip && !isSevenZipArchive)
        {
            return ArchiveExtractionResult.Skipped();
        }

        string? sevenZipPath = null;

        if (isSevenZipArchive)
        {
            if (!settings.Allow7Zip)
            {
                return ArchiveExtractionResult.Skipped();
            }

            sevenZipPath = FindSevenZip();

            if (sevenZipPath is null)
            {
                return ArchiveExtractionResult.Skipped();
            }
        }

        try
        {
            var detection = isZip
                ? DetectZipInstaller(archivePath, settings)
                : DetectSevenZipInstaller(
                    archivePath,
                    sevenZipPath!,
                    settings
                );

            if (detection.Error is not null)
            {
                return ArchiveExtractionResult.Failed(detection.Error);
            }

            if (detection.Entry is null)
            {
                return ArchiveExtractionResult.Skipped();
            }

            return ExtractInstaller(
                archivePath,
                isZip,
                sevenZipPath,
                detection.Entry
            );
        }
        catch (Exception exception)
        {
            return ArchiveExtractionResult.Failed(exception.Message);
        }
    }

    /// <summary>
    /// Extracts the complete contents of an archive that matches a manual
    /// extraction rule. Every entry is extracted into a staging directory on
    /// the archive's volume, then the top-level items are moved into the
    /// download folder and stamped with the archive's download time.
    /// </summary>
    public static ArchiveRuleExtractionResult TryExtractByRules(
        string archivePath,
        IReadOnlyList<ArchiveRule> rules
    )
    {
        var matchingRule = DownloadMatcher.FindMatchingArchiveRule(
            archivePath,
            rules
        );

        if (matchingRule is null)
        {
            return ArchiveRuleExtractionResult.Skipped();
        }

        var extension = Path.GetExtension(archivePath)
            .ToLowerInvariant();

        var isZip = extension == ".zip";
        var isSevenZipArchive = SevenZipExtensions.Contains(extension);

        if (!isZip && !isSevenZipArchive)
        {
            return ArchiveRuleExtractionResult.Skipped();
        }

        string? sevenZipPath = null;

        if (isSevenZipArchive)
        {
            sevenZipPath = FindSevenZip();

            if (sevenZipPath is null)
            {
                return ArchiveRuleExtractionResult.Failed(
                    "7-Zip is required to extract this archive. Install " +
                    "7-Zip and try again."
                );
            }
        }

        try
        {
            return ExtractAllByRule(
                archivePath,
                isZip,
                sevenZipPath,
                matchingRule.ReplaceExisting
            );
        }
        catch (Exception exception)
        {
            return ArchiveRuleExtractionResult.Failed(exception.Message);
        }
    }

    private static ArchiveRuleExtractionResult ExtractAllByRule(
        string archivePath,
        bool isZip,
        string? sevenZipPath,
        bool replaceExisting
    )
    {
        var archiveDirectory = Path.GetDirectoryName(archivePath)
            ?? throw new InvalidOperationException(
                "The archive does not have a parent directory."
            );

        var stagingDirectory = CreateStagingDirectory(archiveDirectory);

        try
        {
            if (isZip)
            {
                ExtractZipAll(archivePath, stagingDirectory);
            }
            else
            {
                ExtractSevenZipAll(
                    sevenZipPath!,
                    archivePath,
                    stagingDirectory
                );
            }

            var topLevelItems = Directory
                .EnumerateFileSystemEntries(stagingDirectory)
                .ToList();

            if (topLevelItems.Count == 0)
            {
                throw new InvalidOperationException(
                    "The archive contains no files."
                );
            }

            var archiveTime = File.GetLastWriteTimeUtc(archivePath);

            var conflict = FindExtractionConflict(
                topLevelItems,
                archiveDirectory,
                archiveTime,
                replaceExisting
            );

            if (conflict is not null)
            {
                return ArchiveRuleExtractionResult.Failed(conflict);
            }

            foreach (var item in topLevelItems)
            {
                var target = Path.Combine(
                    archiveDirectory,
                    Path.GetFileName(item)
                );

                if (Directory.Exists(item))
                {
                    MoveDirectoryMerging(item, target);
                }
                else
                {
                    File.Move(item, target, overwrite: true);
                }
            }

            // The archive's modification time is the download time. Only the
            // top-level items are stamped; nested entries keep the times they
            // had inside the archive.
            foreach (var item in topLevelItems)
            {
                SetArchiveTimestamps(
                    Path.Combine(
                        archiveDirectory,
                        Path.GetFileName(item)
                    ),
                    archiveTime
                );
            }

            try
            {
                File.Delete(archivePath);
            }
            catch (Exception exception)
            {
                return ArchiveRuleExtractionResult.Failed(
                    $"The contents were extracted, but the archive could " +
                    $"not be deleted: {exception.Message}"
                );
            }

            return ArchiveRuleExtractionResult.Extracted(
                topLevelItems
                    .Select(Path.GetFileName)
                    .OfType<string>()
                    .ToList()
            );
        }
        finally
        {
            TryDeleteDirectory(stagingDirectory);
        }
    }

    private static string CreateStagingDirectory(string archiveDirectory)
    {
        var tempRoot = Path.GetTempPath();

        // Stage on the archive's volume so placing the extracted items is a
        // rename instead of a cross-volume copy.
        var stagingParent =
            string.Equals(
                GetVolumeRoot(archiveDirectory),
                GetVolumeRoot(tempRoot),
                AppPlatform.PathComparison
            )
                ? tempRoot
                : archiveDirectory;

        var stagingDirectory = Path.Combine(
            stagingParent,
            $".download-cleanup-{Guid.NewGuid():N}"
        );

        Directory.CreateDirectory(stagingDirectory);

        return stagingDirectory;
    }

    private static string GetVolumeRoot(string path)
    {
        var fullPath = Path.GetFullPath(path);

        if (AppPlatform.IsWindows)
        {
            return Path.GetPathRoot(fullPath) ?? string.Empty;
        }

        // On Unix a filesystem root such as / is shared by many mounts
        // (for example a tmpfs /tmp), so pick the longest matching mount.
        var bestRoot = Path.GetPathRoot(fullPath) ?? "/";

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                var root = drive.RootDirectory.FullName;

                if (root.Length > bestRoot.Length &&
                    fullPath.StartsWith(root, StringComparison.Ordinal))
                {
                    bestRoot = root;
                }
            }
        }
        catch
        {
            // Fall back to the filesystem root.
        }

        return bestRoot;
    }

    private static string? FindExtractionConflict(
        IReadOnlyList<string> topLevelItems,
        string destinationDirectory,
        DateTime archiveTime,
        bool replaceExisting
    )
    {
        foreach (var item in topLevelItems)
        {
            var target = Path.Combine(
                destinationDirectory,
                Path.GetFileName(item)
            );

            var conflict = Directory.Exists(item)
                ? FindDirectoryConflict(
                    item,
                    target,
                    archiveTime,
                    replaceExisting
                )
                : FindFileConflict(
                    item,
                    target,
                    archiveTime,
                    replaceExisting
                );

            if (conflict is not null)
            {
                return conflict;
            }
        }

        return null;
    }

    private static string? FindFileConflict(
        string sourceFile,
        string targetPath,
        DateTime archiveTime,
        bool replaceExisting
    )
    {
        var name = Path.GetFileName(sourceFile);

        if (Directory.Exists(targetPath))
        {
            return $"A folder named {name} already exists in the download " +
                "folder.";
        }

        if (!File.Exists(targetPath))
        {
            return null;
        }

        if (!replaceExisting)
        {
            return $"{name} already exists in the download folder. Enable " +
                "\"Replace existing files\" in the rule to overwrite it.";
        }

        if (File.GetLastWriteTimeUtc(targetPath) > archiveTime)
        {
            return $"{name} already exists and is newer than the archive; " +
                "it was not overwritten.";
        }

        return null;
    }

    private static string? FindDirectoryConflict(
        string sourceDirectory,
        string targetDirectory,
        DateTime archiveTime,
        bool replaceExisting
    )
    {
        var name = Path.GetFileName(sourceDirectory);

        if (File.Exists(targetDirectory))
        {
            return $"A file named {name} already exists in the download " +
                "folder.";
        }

        if (!Directory.Exists(targetDirectory))
        {
            return null;
        }

        if (!replaceExisting)
        {
            return $"The folder {name} already exists in the download " +
                "folder. Enable \"Replace existing files\" in the rule to " +
                "merge into it.";
        }

        foreach (var sourceFile in Directory.EnumerateFiles(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(
                sourceDirectory,
                sourceFile
            );

            var targetFile = Path.Combine(targetDirectory, relativePath);

            if (Directory.Exists(targetFile))
            {
                return $"A folder conflicts with the extracted file " +
                    $"{relativePath}.";
            }

            if (File.Exists(targetFile) &&
                File.GetLastWriteTimeUtc(targetFile) > archiveTime)
            {
                return $"{relativePath} already exists and is newer than " +
                    "the archive; it was not overwritten.";
            }
        }

        foreach (var sourceSubdirectory in Directory.EnumerateDirectories(
                     sourceDirectory,
                     "*",
                     SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(
                sourceDirectory,
                sourceSubdirectory
            );

            if (File.Exists(
                Path.Combine(targetDirectory, relativePath)))
            {
                return $"A file conflicts with the extracted folder " +
                    $"{relativePath}.";
            }
        }

        return null;
    }

    private static void MoveDirectoryMerging(
        string sourceDirectory,
        string targetDirectory
    )
    {
        if (!Directory.Exists(targetDirectory))
        {
            Directory.Move(sourceDirectory, targetDirectory);
            return;
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory))
        {
            File.Move(
                file,
                Path.Combine(targetDirectory, Path.GetFileName(file)),
                overwrite: true
            );
        }

        foreach (var directory in Directory.EnumerateDirectories(
                     sourceDirectory))
        {
            MoveDirectoryMerging(
                directory,
                Path.Combine(targetDirectory, Path.GetFileName(directory))
            );
        }

        Directory.Delete(sourceDirectory);
    }

    private static void SetArchiveTimestamps(
        string path,
        DateTime archiveTime
    )
    {
        if (Directory.Exists(path))
        {
            Directory.SetLastWriteTimeUtc(path, archiveTime);

            try
            {
                Directory.SetCreationTimeUtc(path, archiveTime);
            }
            catch
            {
                // Creation time is not settable on every file system.
            }

            return;
        }

        File.SetLastWriteTimeUtc(path, archiveTime);

        try
        {
            File.SetCreationTimeUtc(path, archiveTime);
        }
        catch
        {
            // Creation time is not settable on every file system.
        }
    }

    private static void ExtractZipAll(
        string archivePath,
        string stagingDirectory
    )
    {
        using var archive = ZipFile.OpenRead(archivePath);

        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var trimmedName = name.TrimEnd('/');

            if (trimmedName.Length == 0 || trimmedName == ".")
            {
                continue;
            }

            // Never trust an archive entry path: a rooted or drive-qualified
            // name would escape the staging directory.
            var destinationPath = ResolveContainedPath(
                stagingDirectory,
                trimmedName
            );

            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(
                Path.GetDirectoryName(destinationPath)!
            );

            entry.ExtractToFile(destinationPath, overwrite: true);

            PreserveUnixPermissions(entry, destinationPath);
        }
    }

    private static void ExtractSevenZipAll(
        string sevenZipPath,
        string archivePath,
        string stagingDirectory
    )
    {
        // Validate every listed entry before extracting so a malicious
        // archive cannot write outside the staging directory.
        var listing = RunSevenZip(
            sevenZipPath,
            ["l", "-slt", "-sccUTF-8", "--", archivePath],
            600_000
        );

        foreach (var entry in ParseSevenZipListing(listing))
        {
            var name = entry.Name.Replace('\\', '/').TrimEnd('/');

            if (name.Length == 0 || name == ".")
            {
                continue;
            }

            ResolveContainedPath(stagingDirectory, name);
        }

        RunSevenZip(
            sevenZipPath,
            ["x", "-y", $"-o{stagingDirectory}", "--", archivePath],
            600_000
        );
    }

    private static (string? Entry, string? Error) DetectZipInstaller(
        string archivePath,
        ArchiveSettings settings)
    {
        List<ArchiveEntry> entries;

        try
        {
            using var archive = ZipFile.OpenRead(archivePath);

            entries = archive.Entries
                .Select(entry =>
                {
                    var name = entry.FullName.Replace('\\', '/');

                    return new ArchiveEntry(
                        Name: name,
                        IsDirectory: name.EndsWith("/")
                    );
                })
                .ToList();
        }
        catch (Exception exception)
        {
            return (null, exception.Message);
        }

        return DetectInstaller(entries, settings);
    }

    private static (string? Entry, string? Error) DetectSevenZipInstaller(
        string archivePath,
        string sevenZipPath,
        ArchiveSettings settings)
    {
        string listing;

        try
        {
            listing = RunSevenZip(
                sevenZipPath,
                ["l", "-slt", "-sccUTF-8", "--", archivePath]
            );
        }
        catch (Exception exception)
        {
            return (null, exception.Message);
        }

        return DetectInstaller(ParseSevenZipListing(listing), settings);
    }

    private static (string? Entry, string? Error) DetectInstaller(
        IReadOnlyList<ArchiveEntry> entries,
        ArchiveSettings settings)
    {
        var fileEntries =
            new List<(string EntryPath, string FileName)>();

        foreach (var entry in entries)
        {
            // Any folder entry, even an empty one, means the archive
            // carries folder structure. Those archives are only handled
            // when the user opted in; the installer itself still has to
            // be the only file.
            if (entry.IsDirectory)
            {
                if (!settings.AllowSubfolders)
                {
                    return (null, null);
                }

                continue;
            }

            var entryPath = entry.Name;

            if (entryPath.Length == 0 || HasUnsafeSegment(entryPath))
            {
                return (null, null);
            }

            if (settings.AllowSubfolders)
            {
                // The installer is identified by its file name while the
                // full entry path remains the extraction reference.
                var fileName = GetEntryFileName(entryPath);

                if (fileName.Length == 0 ||
                    fileName.IndexOfAny(
                        Path.GetInvalidFileNameChars()) >= 0)
                {
                    return (null, null);
                }

                fileEntries.Add((entryPath, fileName));
            }
            else
            {
                // Flat mode: nested entry paths keep disqualifying the
                // archive.
                if (entryPath.Contains('/') ||
                    entryPath.Contains('\\') ||
                    entryPath.IndexOfAny(
                        Path.GetInvalidFileNameChars()) >= 0)
                {
                    return (null, null);
                }

                fileEntries.Add((entryPath, entryPath));
            }
        }

        var installers = fileEntries
            .Where(item => HasInstallerExtension(item.FileName))
            .ToList();

        if (installers.Count != 1)
        {
            return (null, null);
        }

        if (!settings.Lenient && fileEntries.Count != 1)
        {
            return (null, null);
        }

        return (installers[0].EntryPath, null);
    }

    private static string GetEntryFileName(string entryPath)
    {
        // Entry paths may use either separator regardless of the host
        // platform, so split on both.
        var normalized = entryPath.Replace('\\', '/');
        var separatorIndex = normalized.LastIndexOf('/');

        return separatorIndex < 0
            ? normalized
            : normalized[(separatorIndex + 1)..];
    }

    private static bool HasUnsafeSegment(string name)
    {
        return name.Split('/', '\\')
            .Any(segment =>
                string.Equals(segment, "..", StringComparison.Ordinal));
    }

    private static bool HasInstallerExtension(string name)
    {
        var extension = Path.GetExtension(name)
            .ToLowerInvariant();

        return InstallerExtensions.Contains(extension);
    }

    internal static string ComputeExtractedTargetName(
        string archiveFileName,
        string installerFileName)
    {
        var archiveBase = Path.GetFileNameWithoutExtension(archiveFileName);
        var installerBase = Path.GetFileNameWithoutExtension(installerFileName);
        var installerExtension = Path.GetExtension(installerFileName);

        if (installerBase.Length == 0 ||
            string.Equals(
                archiveBase,
                installerBase,
                AppPlatform.PathComparison))
        {
            return installerFileName;
        }

        // Rename only when the archive name carries the version and the
        // installer name does not: the installer name must be the archive
        // name minus a version-like tail. Example:
        //   FreeCommanderXE-64_setup957.zip contains FreeCommanderXE-64_setup.exe
        //   → renamed to FreeCommanderXE-64_setup957.exe
        // while PDFXVE11.zip containing PDFXVE11.exe keeps its name.
        if (archiveBase.StartsWith(installerBase, AppPlatform.PathComparison))
        {
            var tail = archiveBase[installerBase.Length..];

            if (VersionTailRegex.IsMatch(tail))
            {
                return archiveBase + installerExtension;
            }
        }

        return installerFileName;
    }

    private static ArchiveExtractionResult ExtractInstaller(
        string archivePath,
        bool isZip,
        string? sevenZipPath,
        string installerEntryName)
    {
        var archiveDirectory = Path.GetDirectoryName(archivePath)
            ?? throw new InvalidOperationException(
                "The archive does not have a parent directory."
            );

        // The installer's file name drives the target name; the full entry
        // path (subfolder mode) is only the extraction reference.
        var targetName = ComputeExtractedTargetName(
            Path.GetFileName(archivePath),
            GetEntryFileName(installerEntryName)
        );

        var targetPath = Path.Combine(archiveDirectory, targetName);

        var tempDirectory = Path.Combine(
            Path.GetTempPath(),
            "DownloadCleanup",
            Guid.NewGuid().ToString("N")
        );

        try
        {
            Directory.CreateDirectory(tempDirectory);

            var extractedPath = isZip
                ? ExtractZipEntry(archivePath, installerEntryName, tempDirectory)
                : ExtractSevenZipEntry(
                    sevenZipPath!,
                    archivePath,
                    installerEntryName,
                    tempDirectory
                );

            // The archive's modification time is the download time and drives
            // the sync-based sorting of the download folder. The extracted
            // installer inherits it so the archive can be removed.
            var archiveTime = File.GetLastWriteTimeUtc(archivePath);
            var targetExists = File.Exists(targetPath);

            // A re-download of the same installer is expected to replace the
            // old file, but never clobber one that is newer than the archive.
            if (targetExists &&
                File.GetLastWriteTimeUtc(targetPath) > archiveTime)
            {
                return ArchiveExtractionResult.Failed(
                    $"A file named {targetName} already exists and is newer " +
                    "than the archive; it was not overwritten."
                );
            }

            // Move into the download folder only after a complete, successful
            // extraction, so a failed extraction never damages existing files.
            File.Move(extractedPath, targetPath, overwrite: true);

            if (targetExists)
            {
                AuditLogger.Write(
                    $"replaced | {targetPath} | by archive={archivePath}"
                );
            }

            File.SetLastWriteTimeUtc(targetPath, archiveTime);

            try
            {
                // Creation time is not settable on every file system (for
                // example Linux); it is a best-effort extra.
                File.SetCreationTimeUtc(targetPath, archiveTime);
            }
            catch
            {
                // Ignore; the modification time above is what matters.
            }

            try
            {
                File.Delete(archivePath);
            }
            catch (Exception exception)
            {
                return ArchiveExtractionResult.Failed(
                    $"The installer was extracted to {targetName}, but the " +
                    $"archive could not be deleted: {exception.Message}"
                );
            }

            return ArchiveExtractionResult.Extracted(targetPath);
        }
        catch (Exception exception)
        {
            return ArchiveExtractionResult.Failed(exception.Message);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    private static string ExtractZipEntry(
        string archivePath,
        string entryName,
        string tempDirectory)
    {
        using var archive = ZipFile.OpenRead(archivePath);

        var entry = archive.Entries.FirstOrDefault(candidate =>
            string.Equals(
                candidate.FullName.Replace('\\', '/'),
                entryName,
                StringComparison.Ordinal)
        );

        if (entry is null)
        {
            throw new InvalidOperationException(
                "The installer entry could no longer be found in the archive."
            );
        }

        // Nested entry paths (subfolder mode) are extracted flat into the
        // temporary directory; .NET does not create missing directories.
        var destinationPath = Path.Combine(
            tempDirectory,
            GetEntryFileName(entryName)
        );

        entry.ExtractToFile(destinationPath, overwrite: true);

        PreserveUnixPermissions(entry, destinationPath);

        return destinationPath;
    }

    private static void PreserveUnixPermissions(
        ZipArchiveEntry entry,
        string destinationPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // The high 16 bits of ExternalAttributes store the Unix mode.
        var mode = (UnixFileMode)((uint)entry.ExternalAttributes >> 16);

        if (mode == UnixFileMode.None)
        {
            return;
        }

        const UnixFileMode PermissionMask =
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.GroupRead |
            UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite |
            UnixFileMode.OtherExecute;

        try
        {
            File.SetUnixFileMode(destinationPath, mode & PermissionMask);
        }
        catch
        {
            // File systems without Unix permission support are fine.
        }
    }

    private static string ExtractSevenZipEntry(
        string sevenZipPath,
        string archivePath,
        string entryName,
        string tempDirectory)
    {
        // Never trust an archive entry path: a rooted or drive-qualified
        // name would make Path.Combine escape the temporary directory.
        var extractedPath = ResolveContainedPath(tempDirectory, entryName);

        RunSevenZip(
            sevenZipPath,
            ["x", "-y", $"-o{tempDirectory}", "--", archivePath, entryName]
        );

        if (!File.Exists(extractedPath))
        {
            throw new InvalidOperationException(
                "7-Zip did not extract the expected installer file."
            );
        }

        return extractedPath;
    }

    private static string ResolveContainedPath(
        string rootDirectory,
        string relativePath)
    {
        var root = Path.GetFullPath(rootDirectory);
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath));

        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(
                rootWithSeparator,
                AppPlatform.PathComparison))
        {
            throw new InvalidOperationException(
                "The archive entry points outside the extraction directory."
            );
        }

        return candidate;
    }

    private static string RunSevenZip(
        string sevenZipPath,
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds = 60_000)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = sevenZipPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException(
                "7-Zip could not be started."
            );

        // Read both pipes concurrently: reading one to the end first can
        // deadlock when 7-Zip fills the other pipe's buffer.
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort; the timeout error below is what matters.
            }

            throw new TimeoutException(
                $"7-Zip did not finish within " +
                $"{timeoutMilliseconds / 1000} seconds."
            );
        }

        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            var message = string.IsNullOrWhiteSpace(error)
                ? output
                : error;

            throw new InvalidOperationException(
                $"7-Zip failed with exit code {process.ExitCode}: " +
                message.Trim()
            );
        }

        return output;
    }

    private static List<ArchiveEntry> ParseSevenZipListing(string output)
    {
        var entries = new List<ArchiveEntry>();

        // The header block before the separator describes the archive itself,
        // never an entry; entry blocks only appear after the separator.
        var separatorIndex = output.IndexOf(
            "----------",
            StringComparison.Ordinal
        );

        if (separatorIndex < 0)
        {
            return entries;
        }

        var blocks = SplitListingIntoBlocks(output[(separatorIndex + 10)..]);

        foreach (var block in blocks)
        {
            string? path = null;
            var isDirectory = false;

            foreach (var line in block)
            {
                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    path = line["Path = ".Length..].Trim();
                }
                else if (line.StartsWith(
                        "Folder = ",
                        StringComparison.Ordinal))
                {
                    isDirectory |= string.Equals(
                        line["Folder = ".Length..].Trim(),
                        "+",
                        StringComparison.Ordinal);
                }
                else if (line.StartsWith(
                        "Attributes = ",
                        StringComparison.Ordinal))
                {
                    // 7z listings carry no Folder attribute; directories are
                    // identified by the D attribute token instead.
                    isDirectory |= line["Attributes = ".Length..]
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Contains("D", StringComparer.Ordinal);
                }
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                entries.Add(new ArchiveEntry(path, isDirectory));
            }
        }

        return entries;
    }

    private static List<List<string>> SplitListingIntoBlocks(string listing)
    {
        var blocks = new List<List<string>>();
        var current = new List<string>();

        foreach (var rawLine in listing.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');

            if (line.Trim().Length == 0)
            {
                if (current.Count > 0)
                {
                    blocks.Add(current);
                    current = new List<string>();
                }

                continue;
            }

            current.Add(line);
        }

        if (current.Count > 0)
        {
            blocks.Add(current);
        }

        return blocks;
    }

    private static string? FindSevenZip()
    {
        if (AppPlatform.IsWindows)
        {
            return SevenZipLocations.FirstOrDefault(File.Exists)
                ?? AppPlatform.FindExecutableOnPath("7z.exe");
        }

        // 7-Zip for Linux ships as 7zz; the p7zip packages provide 7z and
        // 7za. They share the command line interface used below.
        return new[] { "7zz", "7z", "7za" }
            .Select(AppPlatform.FindExecutableOnPath)
            .FirstOrDefault(candidate => candidate is not null);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // The temporary directory is best-effort cleanup.
        }
    }
}

internal static class AppPlatform
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    // Windows file systems are case-insensitive; Unix file systems are not,
    // so path and filename comparisons must match the platform semantics.
    public static StringComparison PathComparison =>
        IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string? FindExecutableOnPath(string name)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH");

        if (string.IsNullOrWhiteSpace(pathVariable))
        {
            return null;
        }

        foreach (var directory in pathVariable.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (directory.Length == 0)
            {
                continue;
            }

            var candidate = Path.Combine(directory, name);

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Opens a file with the platform shell. Output is redirected so a
    /// launched application can never write into the native messaging
    /// stream, which would corrupt the protocol framing.
    /// </summary>
    public static void OpenInShell(string path)
    {
        if (IsWindows)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });

            return;
        }

        var opener = FindExecutableOnPath("xdg-open")
            ?? throw new InvalidOperationException(
                "Opening files requires xdg-open (xdg-utils) on this system."
            );

        var startInfo = new ProcessStartInfo
        {
            FileName = opener,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add(path);

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("xdg-open could not be started.");

        // Discard asynchronously; xdg-open delegates to the desktop
        // environment and exits on its own.
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
    }
}

internal static class AppPaths
{
    private static string? configurationDirectory;
    private static string? dataDirectory;

    public static string ConfigurationDirectory =>
        configurationDirectory ??= ResolveConfigurationDirectory();

    /// <summary>
    /// Machine-local deployment directory for the host binary, the unpacked
    /// extension, and (on Windows) the native messaging manifest.
    /// </summary>
    public static string DataDirectory =>
        dataDirectory ??= ResolveDataDirectory();

    public static string DefaultManagedDirectory =>
        IsWindows
            ? @"C:\CHANGE-ME\SyncedDownloads"
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "CHANGE-ME",
                "Downloads"
            );

    /// <summary>
    /// Base directory for browser configuration on Unix systems:
    /// $XDG_CONFIG_HOME when set, otherwise ~/.config.
    /// </summary>
    public static string UnixConfigurationBaseDirectory
    {
        get
        {
            var xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

            return !string.IsNullOrWhiteSpace(xdgConfigHome) &&
                Path.IsPathRooted(xdgConfigHome)
                ? xdgConfigHome
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".config"
                );
        }
    }

    private static bool IsWindows => OperatingSystem.IsWindows();

    private static string ResolveConfigurationDirectory()
    {
        if (IsWindows)
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DownloadCleanup"
            );
        }

        return Path.Combine(UnixConfigurationBaseDirectory, "DownloadCleanup");
    }

    private static string ResolveDataDirectory()
    {
        if (IsWindows)
        {
            // On Windows the deployment and the configuration share one
            // local directory.
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DownloadCleanup"
            );
        }

        // XDG convention: $XDG_DATA_HOME when set, otherwise ~/.local/share.
        var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

        var baseDirectory =
            !string.IsNullOrWhiteSpace(xdgDataHome) && Path.IsPathRooted(xdgDataHome)
                ? xdgDataHome
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".local",
                    "share"
                );

        return Path.Combine(baseDirectory, "DownloadCleanup");
    }
}

internal static class ExtensionIdentity
{
    // extension\manifest.json contains a "key" field; Chromium derives the
    // extension ID from that public key, so the ID is identical on every
    // machine and browser. Changing the key changes the ID.
    //
    // Firefox uses browser_specific_settings.gecko.id from the same
    // manifest instead; InstallerMode reads it from the embedded copy when
    // it generates the Firefox host manifest.
    public const string PinnedExtensionId =
        "kapodfmhkhfpnphneadfnnbdjbfahbep";
}

/// <summary>
/// The published single-file executable is also the end-user installer:
/// "install" deploys the embedded extension plus the host itself into the
/// machine-local data directory and registers the native messaging host
/// for every Chromium-based browser; "uninstall" removes it again.
/// </summary>
internal static class InstallerMode
{
    public const string HostName = "com.downloadcleanup.host";

    // The deployed binary is only an .exe on Windows; the install scripts
    // and documentation use DownloadCleanup.Host elsewhere.
    public static string HostExecutableName =>
        OperatingSystem.IsWindows()
            ? "DownloadCleanup.Host.exe"
            : "DownloadCleanup.Host";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static bool IsInstallerCommand(string candidate)
    {
        var command = candidate.ToLowerInvariant().TrimStart('-', '/');

        return command is "install" or "uninstall";
    }

    public static void Run(string[] args)
    {
        var command = args[0].ToLowerInvariant().TrimStart('-', '/');

        switch (command)
        {
            case "install":
                Install();
                break;

            case "uninstall":
                Uninstall();
                break;

            default:
                Console.WriteLine($"Unknown command: {args[0]}");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine($"  {HostExecutableName} install    set up Download Cleanup on this computer");
                Console.WriteLine($"  {HostExecutableName} uninstall  remove it again");
                break;
        }
    }

    private static void Install()
    {
        var installDirectory = AppPaths.DataDirectory;
        Directory.CreateDirectory(installDirectory);

        var targetExecutablePath = Path.Combine(
            installDirectory,
            HostExecutableName
        );

        // The native messaging manifest must reference a stable location,
        // so an executable started from a download folder copies itself
        // into place. Running from the install directory already is fine.
        var processPath = Environment.ProcessPath;

        if (processPath is not null &&
            !string.Equals(
                Path.GetFullPath(processPath),
                Path.GetFullPath(targetExecutablePath),
                AppPlatform.PathComparison))
        {
            File.Copy(processPath, targetExecutablePath, overwrite: true);
        }

        Console.WriteLine("Deployed host binary:");
        Console.WriteLine($"  {targetExecutablePath}");

        var extensionDirectory = Path.Combine(installDirectory, "extension");
        var fileCount = ExtractEmbeddedExtension(extensionDirectory);

        Console.WriteLine($"Extracted extension ({fileCount} files):");
        Console.WriteLine($"  {extensionDirectory}");

        RegisterBrowsers(targetExecutablePath);

        Console.WriteLine();
        Console.WriteLine("Next steps:");
        Console.WriteLine("  1. Open the browser's extensions page:");
        Console.WriteLine("       brave://extensions  (Brave)  or  chrome://extensions");
        Console.WriteLine("  2. Enable Developer mode, click \"Load unpacked\", and select:");
        Console.WriteLine($"       {extensionDirectory}");
        Console.WriteLine("  3. Confirm the loaded extension ID is:");
        Console.WriteLine($"       {ExtensionIdentity.PinnedExtensionId}");
        Console.WriteLine();
        Console.WriteLine("  Firefox (development, temporary until restart):");
        Console.WriteLine("       about:debugging#/runtime/this-firefox");
        Console.WriteLine("       -> Load Temporary Add-on -> select manifest.json");
        Console.WriteLine("  Firefox (permanent): install the signed add-on from");
        Console.WriteLine("       addons.mozilla.org");
        Console.WriteLine();
        Console.WriteLine("Re-running 'install' refreshes the deployed files.");
    }

    private static void RegisterBrowsers(string targetExecutablePath)
    {
        if (OperatingSystem.IsWindows())
        {
            var manifestPath = Path.Combine(
                AppPaths.DataDirectory,
                $"{HostName}.json"
            );
            WriteManifest(manifestPath, targetExecutablePath);

            Console.WriteLine("Generated native messaging manifest:");
            Console.WriteLine($"  {manifestPath}");

            var registryRoots = new[]
            {
                @"Software\BraveSoftware\Brave-Browser",
                @"Software\Google\Chrome",
                @"Software\Chromium",
                @"Software\Microsoft\Edge"
            };

            foreach (var registryRoot in registryRoots)
            {
                var keyPath = $@"{registryRoot}\NativeMessagingHosts\{HostName}";

                using var key = Microsoft.Win32.Registry.CurrentUser
                    .CreateSubKey(keyPath);
                key.SetValue(null, manifestPath);

                Console.WriteLine($"Registered: HKCU\\{keyPath}");
            }

            RegisterFirefoxOnWindows(targetExecutablePath);

            return;
        }

        var registered = 0;

        foreach (var browserDirectory in GetUnixBrowserDirectories())
        {
            if (!Directory.Exists(browserDirectory))
            {
                continue;
            }

            var manifestDirectory = Path.Combine(
                browserDirectory,
                "NativeMessagingHosts"
            );
            Directory.CreateDirectory(manifestDirectory);

            var manifestPath = Path.Combine(
                manifestDirectory,
                $"{HostName}.json"
            );
            WriteManifest(manifestPath, targetExecutablePath);

            Console.WriteLine($"Registered: {manifestPath}");
            registered++;
        }

        if (registered == 0)
        {
            // No browser has been started yet; fall back to Chromium so a
            // fresh installation still works out of the box.
            var manifestDirectory = Path.Combine(
                GetUnixBrowserDirectories()[0],
                "NativeMessagingHosts"
            );
            Directory.CreateDirectory(manifestDirectory);

            var manifestPath = Path.Combine(
                manifestDirectory,
                $"{HostName}.json"
            );
            WriteManifest(manifestPath, targetExecutablePath);

            Console.WriteLine(
                "No existing browser configuration found; registered for Chromium:"
            );
            Console.WriteLine($"  {manifestPath}");
        }

        RegisterFirefoxOnUnix(targetExecutablePath);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RegisterFirefoxOnWindows(string targetExecutablePath)
    {
        var manifestPath = Path.Combine(
            AppPaths.DataDirectory,
            $"{HostName}.firefox.json"
        );

        WriteFirefoxManifest(manifestPath, targetExecutablePath);

        // Per-user registration; no administrator rights are required.
        var keyPath = $@"Software\Mozilla\NativeMessagingHosts\{HostName}";

        using var key = Microsoft.Win32.Registry.CurrentUser
            .CreateSubKey(keyPath);
        key.SetValue(null, manifestPath);

        Console.WriteLine("Generated Firefox native messaging manifest:");
        Console.WriteLine($"  {manifestPath}");
        Console.WriteLine($"Registered: HKCU\\{keyPath}");
    }

    private static void RegisterFirefoxOnUnix(string targetExecutablePath)
    {
        var firefoxRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".mozilla"
        );

        if (!Directory.Exists(firefoxRoot))
        {
            Console.WriteLine(
                "Firefox configuration not found; skipped Firefox registration."
            );
            return;
        }

        var manifestDirectory = Path.Combine(
            firefoxRoot,
            "native-messaging-hosts"
        );
        Directory.CreateDirectory(manifestDirectory);

        var manifestPath = Path.Combine(
            manifestDirectory,
            $"{HostName}.json"
        );

        WriteFirefoxManifest(manifestPath, targetExecutablePath);

        Console.WriteLine($"Registered for Firefox: {manifestPath}");
    }

    private static void Uninstall()
    {
        UnregisterBrowsers();

        var installDirectory = AppPaths.DataDirectory;

        // User data (config.json, audit.log) is intentionally kept.
        TryDeleteDirectory(Path.Combine(installDirectory, "extension"));
        TryDeleteFile(Path.Combine(installDirectory, $"{HostName}.json"));
        TryDeleteFile(
            Path.Combine(installDirectory, $"{HostName}.firefox.json")
        );

        var targetExecutablePath = Path.Combine(
            installDirectory,
            HostExecutableName
        );

        if (File.Exists(targetExecutablePath))
        {
            try
            {
                File.Delete(targetExecutablePath);
                Console.WriteLine($"Removed: {targetExecutablePath}");
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // The uninstall may be running from this very executable;
                // renaming a running binary is allowed, deleting is not.
                var renamedPath = targetExecutablePath + ".uninstalled";

                try
                {
                    File.Move(
                        targetExecutablePath,
                        renamedPath,
                        overwrite: true);

                    Console.WriteLine(
                        "The running executable was renamed; delete it later:"
                    );
                    Console.WriteLine($"  {renamedPath}");
                }
                catch (Exception renameException)
                {
                    Console.WriteLine(
                        $"Could not remove {targetExecutablePath}:"
                    );
                    Console.WriteLine($"  {renameException.Message}");
                    Console.WriteLine("Delete it manually after closing this window.");
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            // Deployments created before the platform-aware name used the
            // Windows-style filename on Linux too.
            TryDeleteFile(Path.Combine(
                installDirectory,
                "DownloadCleanup.Host.exe"
            ));
        }

        Console.WriteLine();
        Console.WriteLine("Browser registrations were removed. User settings");
        Console.WriteLine(
            $"(config.json, audit.log) were kept in {AppPaths.ConfigurationDirectory}."
        );
    }

    private static void UnregisterBrowsers()
    {
        if (OperatingSystem.IsWindows())
        {
            var registryRoots = new[]
            {
                @"Software\BraveSoftware\Brave-Browser",
                @"Software\Google\Chrome",
                @"Software\Chromium",
                @"Software\Microsoft\Edge"
            };

            foreach (var registryRoot in registryRoots)
            {
                var keyPath = $@"{registryRoot}\NativeMessagingHosts\{HostName}";

                if (Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath) is
                    not null)
                {
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(keyPath);
                    Console.WriteLine($"Removed registration: HKCU\\{keyPath}");
                }
            }

            var firefoxKeyPath =
                $@"Software\Mozilla\NativeMessagingHosts\{HostName}";

            if (Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    firefoxKeyPath) is not null)
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(
                    firefoxKeyPath
                );
                Console.WriteLine(
                    $"Removed registration: HKCU\\{firefoxKeyPath}"
                );
            }

            return;
        }

        foreach (var browserDirectory in GetUnixBrowserDirectories())
        {
            var manifestPath = Path.Combine(
                browserDirectory,
                "NativeMessagingHosts",
                $"{HostName}.json"
            );

            if (File.Exists(manifestPath))
            {
                File.Delete(manifestPath);
                Console.WriteLine($"Removed: {manifestPath}");
            }
        }

        var firefoxManifestPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".mozilla",
            "native-messaging-hosts",
            $"{HostName}.json"
        );

        if (File.Exists(firefoxManifestPath))
        {
            File.Delete(firefoxManifestPath);
            Console.WriteLine($"Removed: {firefoxManifestPath}");
        }
    }

    private static string[] GetUnixBrowserDirectories()
    {
        var configBase = AppPaths.UnixConfigurationBaseDirectory;

        return
        [
            Path.Combine(configBase, "chromium"),
            Path.Combine(configBase, "BraveSoftware", "Brave-Browser"),
            Path.Combine(configBase, "google-chrome"),
            Path.Combine(configBase, "microsoft-edge")
        ];
    }

    private static void WriteManifest(string manifestPath, string hostPath)
    {
        var manifest = new
        {
            name = HostName,
            description = "Download Cleanup native filesystem helper",
            path = hostPath,
            type = "stdio",
            allowed_origins = new[]
            {
                $"chrome-extension://{ExtensionIdentity.PinnedExtensionId}/"
            }
        };

        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, ManifestJsonOptions)
        );
    }

    private static void WriteFirefoxManifest(
        string manifestPath,
        string hostPath)
    {
        var manifest = new
        {
            name = HostName,
            description = "Download Cleanup native filesystem helper",
            path = hostPath,
            type = "stdio",
            allowed_extensions = new[]
            {
                GetFirefoxExtensionId()
            }
        };

        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, ManifestJsonOptions)
        );
    }

    private static string GetFirefoxExtensionId()
    {
        var assembly = typeof(InstallerMode).Assembly;

        using var stream = assembly.GetManifestResourceStream(
            "extension/manifest.json"
        ) ?? throw new InvalidOperationException(
            "The embedded extension manifest was not found."
        );

        using var document = JsonDocument.Parse(stream);

        return document.RootElement
            .GetProperty("browser_specific_settings")
            .GetProperty("gecko")
            .GetProperty("id")
            .GetString()
            ?? throw new InvalidOperationException(
                "The Firefox extension ID is missing from the extension manifest."
            );
    }

    private static int ExtractEmbeddedExtension(string extensionDirectory)
    {
        // Clear the previous deployment so files removed from the extension
        // do not linger next to the current ones.
        try
        {
            if (Directory.Exists(extensionDirectory))
            {
                Directory.Delete(extensionDirectory, recursive: true);
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                $"Could not clear {extensionDirectory}: {exception.Message}"
            );
        }

        Directory.CreateDirectory(extensionDirectory);

        var assembly = typeof(InstallerMode).Assembly;
        const string resourcePrefix = "extension/";

        var written = 0;

        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(resourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var relativeName = resourceName[resourcePrefix.Length..];

            var destinationPath = Path.Combine(
                extensionDirectory,
                relativeName.Replace('/', Path.DirectorySeparatorChar)
            );

            // Defense against unexpected resource names: never write
            // outside the extension directory.
            var fullExtensionDirectory = Path.GetFullPath(extensionDirectory) +
                Path.DirectorySeparatorChar;

            if (!Path.GetFullPath(destinationPath).StartsWith(
                    fullExtensionDirectory,
                    AppPlatform.PathComparison))
            {
                continue;
            }

            using var resourceStream =
                assembly.GetManifestResourceStream(resourceName);

            if (resourceStream is null)
            {
                continue;
            }

            var destinationDirectory = Path.GetDirectoryName(destinationPath);

            if (destinationDirectory is not null)
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            using var destinationStream = File.Create(destinationPath);
            resourceStream.CopyTo(destinationStream);

            written++;
        }

        return written;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                Console.WriteLine($"Removed: {path}");
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Could not remove {path}: {exception.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                Console.WriteLine($"Removed: {path}");
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Could not remove {path}: {exception.Message}");
        }
    }
}

internal sealed record AppConfig(List<string> ManagedDirectories)
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static string ApplicationDirectory => AppPaths.ConfigurationDirectory;

    private static readonly string ConfigurationPath = Path.Combine(
        ApplicationDirectory,
        "config.json"
    );

    public static AppConfig Load()
    {
        Directory.CreateDirectory(ApplicationDirectory);

        if (!File.Exists(ConfigurationPath))
        {
            var defaultConfig = new AppConfig(
                ManagedDirectories: new List<string>
                {
                    AppPaths.DefaultManagedDirectory
                }
            );

            File.WriteAllText(
                ConfigurationPath,
                JsonSerializer.Serialize(defaultConfig, ConfigJsonOptions)
            );


            return defaultConfig;
        }

        var json = File.ReadAllText(ConfigurationPath);

        return JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions)
            ?? throw new InvalidOperationException(
                "Native helper configuration is invalid."
            );
    }
}

internal static class AuditLogger
{
    private static string ApplicationDirectory => AppPaths.ConfigurationDirectory;

    public static void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(ApplicationDirectory);

            var logPath = Path.Combine(ApplicationDirectory, "audit.log");
            var line = $"{DateTimeOffset.Now:O} | {message}{Environment.NewLine}";

            File.AppendAllText(logPath, line);
        }
        catch (Exception exception)
        {
            // Auditing must never turn an already completed file operation
            // into a reported failure.
            Console.Error.WriteLine(
                $"Audit log write failed: {exception.Message}"
            );
        }
    }
}

internal static class NativeMessageProtocol
{
    private static readonly Stream StandardInput = Console.OpenStandardInput();
    private static readonly Stream StandardOutput = Console.OpenStandardOutput();

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<JsonDocument?> ReadAsync()
    {
        var lengthBuffer = new byte[4];
        var readLength = await ReadExactlyAsync(StandardInput, lengthBuffer);

        if (readLength == 0)
        {
            return null;
        }

        if (readLength != 4)
        {
            throw new InvalidOperationException(
                "Could not read Native Messaging message length."
            );
        }

        var messageLength = BitConverter.ToInt32(lengthBuffer, 0);

        if (messageLength <= 0 || messageLength > 1024 * 1024)
        {
            throw new InvalidOperationException("Invalid Native Messaging message length.");
        }

        var payload = new byte[messageLength];
        var payloadRead = await ReadExactlyAsync(StandardInput, payload);

        if (payloadRead != messageLength)
        {
            throw new InvalidOperationException(
                "Could not read complete Native Messaging message."
            );
        }

        return JsonDocument.Parse(payload);
    }

    public static async Task WriteAsync(object response)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            response,
            ResponseJsonOptions
        );

        var length = BitConverter.GetBytes(payload.Length);

        await StandardOutput.WriteAsync(length);
        await StandardOutput.WriteAsync(payload);
        await StandardOutput.FlushAsync();
    }

    private static async Task<int> ReadExactlyAsync(Stream stream, byte[] buffer)
    {
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(
                buffer.AsMemory(totalRead, buffer.Length - totalRead)
            );

            if (read == 0)
            {
                return totalRead;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
