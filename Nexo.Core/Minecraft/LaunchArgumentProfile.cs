using CmlLib.Core;
using CmlLib.Core.ProcessBuilder;
using CmlLib.Core.Rules;
using CmlLib.Core.Version;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Minecraft;

/// <summary>Normalize the arguments that apply to this launch only, after evaluating OS and feature rules.</summary>
internal sealed class LaunchArgumentProfile(MinecraftLauncher launcher, bool resolution)
{
    private readonly RulesEvaluatorContext _rules = resolution ? launcher.RulesContext with
    {
        Features = launcher.RulesContext.Features.Append("has_custom_resolution").ToHashSet()
    } : launcher.RulesContext;

    private IEnumerable<string> Applicable(IEnumerable<MArgument> args) =>
        args.Where(a => launcher.RulesEvaluator.Match(a.Rules, _rules)).SelectMany(a => a.Values);

    internal MArgument[] Jvm(IVersion profile, List<MArgument> extra)
    {
        var fromProfile = profile.ConcatInheritedJvmArguments().ToArray();
        var tokens = Applicable(fromProfile.Length == 0 ? MLaunchOption.DefaultJvmArguments : fromProfile)
            .Concat(Applicable(extra)).ToArray();
        return [new MArgument(Merge(tokens, jvm: true, optiFineForge: false))];
    }

    internal IVersion Game(IVersion profile, GameInstance instance, IReadOnlyList<MArgument> extra, bool omitVersionType)
    {
        bool Has(LoaderType type) => !instance.Loaders.IsDefaultOrEmpty && instance.Loaders.Any(l => l.Type == type);
        var cleanroom = Has(LoaderType.Cleanroom);
        var optiFine = Has(LoaderType.OptiFine);
        var forgeTweaker = optiFine && (Has(LoaderType.Forge) || Has(LoaderType.LiteLoader));
        var tokens = Applicable(profile.ConcatInheritedGameArguments()).ToArray();
        var all = BindPlayerArguments(tokens, Applicable(extra));
        var args = Merge(all, jvm: false, forgeTweaker, omitVersionType);
        if (!cleanroom && !optiFine && tokens.SequenceEqual(args)) return profile;

        // Keep the parent chain for its jar, assets, native classifiers and logging metadata.
        var child = profile.ToMutableVersion();
        var current = child;
        MLibrary? optiFineJar = null;
        while (true)
        {
            if (current == child) current.GameArguments = [new MArgument(args)];
            else current.GameArgumentsForBaseVersion.Clear();
            if (cleanroom) current.LibraryList.RemoveAll(l => IsIncompatibleWithCleanroom(l.Name));
            if (optiFine)
            {
                foreach (var library in current.LibraryList)
                    if (IsOptiFine(library) && library.IsClientRequired && launcher.RulesEvaluator.Match(library.Rules, _rules))
                        optiFineJar ??= library;
                current.LibraryList.RemoveAll(IsOptiFine);
            }
            if (current.ParentVersion is not { } parent) break;
            var next = parent.ToMutableVersion();
            current.ParentVersion = next;
            current = next;
        }
        if (optiFineJar is not null)
        {
            // The game jar is appended by the process builder. Leave one ordinary library after OptiFine.
            var last = current.LibraryList.FindLastIndex(l => l.Artifact is not null && l.IsClientRequired &&
                !l.Name.StartsWith("nexo.classpath:", StringComparison.Ordinal) && launcher.RulesEvaluator.Match(l.Rules, _rules));
            current.LibraryList.Insert(last < 0 ? current.LibraryList.Count : last, optiFineJar);
        }
        return child;
    }

    // Old imported profiles can contain a literal player name. The game must receive
    // the current verified player exactly once, even when a suffix repeats a flag.
    // A suffix cannot introduce a new option carrying credentials.
    private static string[] BindPlayerArguments(string[] profile, IEnumerable<string> extra)
    {
        static (string Key, string Value) PlayerOption(string option)
        {
            if (!option.StartsWith("--", StringComparison.Ordinal)) return default;
            var equals = option.IndexOf('=');
            var key = equals < 0 ? option : option[..equals];
            return key.ToLowerInvariant() switch
            {
                "--username" => ("--username", "${auth_player_name}"),
                "--uuid" => ("--uuid", "${auth_uuid}"),
                "--usertype" => ("--userType", "${user_type}"),
                "--accesstoken" => ("--accessToken", "${auth_access_token}"),
                "--session" => ("--session", "${auth_session}"),
                "--xuid" => ("--xuid", "${auth_xuid}"),
                "--clientid" => ("--clientId", "${clientid}"),
                _ => default
            };
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>(profile.Length);
        void Append(string[] input, bool fromProfile)
        {
            for (var i = 0; i < input.Length; i++)
            {
                var token = input[i];
                var (key, value) = PlayerOption(token);
                if (key is null) { output.Add(token); continue; }
                if (!token.Contains('=') && i + 1 < input.Length && !input[i + 1].StartsWith("--", StringComparison.Ordinal)) i++;
                if (!fromProfile || !seen.Add(key)) continue;
                output.Add(key);
                output.Add(value);
            }
        }
        Append(profile, true);
        Append(extra.ToArray(), false);
        return [.. output];
    }

    private static bool IsOptiFine(MLibrary library) => library.Artifact is not null &&
        library.Name.StartsWith("optifine:OptiFine:", StringComparison.OrdinalIgnoreCase);

    private static bool IsIncompatibleWithCleanroom(string name) =>
        name.StartsWith("org.lwjgl.lwjgl:lwjgl:2.9.4", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("net.java.dev.jna:platform:3.4.0", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("com.ibm.icu:icu4j-core-mojang:51.2", StringComparison.OrdinalIgnoreCase);

    // The builder wraps whitespace and inserts a single backslash before each quote.
    // On Windows a run of slashes before that quote (or the final wrapper) must be doubled.
    internal static string PrepareForBuilder(string token)
    {
        if (token.Contains('\0')) throw new InvalidDataException("启动参数中不能包含空字符。");
        if (!token.Contains("\\\"", StringComparison.Ordinal) && !token.EndsWith('\\')) return token;
        var quoted = token.Any(char.IsWhiteSpace);
        var result = new System.Text.StringBuilder(token.Length);
        for (var i = 0; i < token.Length;)
        {
            var start = i;
            while (i < token.Length && token[i] == '\\') i++;
            var duplicate = i == token.Length ? quoted : token[i] == '"';
            result.Append('\\', (i - start) * (duplicate ? 2 : 1));
            if (i < token.Length) result.Append(token[i++]);
        }
        return result.ToString();
    }

    private static List<string> Merge(string[] tokens, bool jvm, bool optiFineForge, bool omitVersionType = false)
    {
        var result = new List<string>(tokens.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var moveTweaker = false;
        for (var i = 0; i < tokens.Length;)
        {
            var token = tokens[i++];
            // Keep positional arguments, including wrapper path, main class and old game logins.
            if (!token.StartsWith('-')) { result.Add(PrepareForBuilder(token)); continue; }
            if (omitVersionType && token == "--versionType" && i < tokens.Length &&
                tokens[i] is "${version_type}" or "{version_type}")
            {
                i++;
                continue;
            }
            if (jvm && token == "-XX:MaxDirectMemorySize=256M") continue;
            if (optiFineForge && token == "--tweakClass" && i < tokens.Length &&
                tokens[i] is "optifine.OptiFineTweaker" or "optifine.OptiFineForgeTweaker")
            {
                moveTweaker = true;
                i++;
                continue;
            }
            var start = i - 1;
            while (i < tokens.Length && !tokens[i].StartsWith('-')) i++;
            // Treat repeatable options as a unit. Two different --add-opens or --tweakClass values must survive.
            if (!seen.Add(i == start + 1 ? token : string.Join("\0", tokens, start, i - start))) continue;
            for (var n = start; n < i; n++) result.Add(PrepareForBuilder(tokens[n]));
        }
        if (moveTweaker) result.AddRange(["--tweakClass", "optifine.OptiFineForgeTweaker"]);
        return result;
    }
}
