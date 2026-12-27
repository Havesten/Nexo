using System.Diagnostics;
using System.Text;

namespace Nexo.Core.Minecraft;

internal static class JavaLaunchBootstrap
{
    internal const string OpenLoader = "--add-opens=java.base/jdk.internal.loader=ALL-UNNAMED";
    private const int ClasspathChunkSize = 8000;
    private const string ClasspathVariablePrefix = "NEXO_JAVA_CLASSPATH_";

    internal static void EncodeGameProcess(ProcessStartInfo info)
    {
        var args = InstanceService.SplitCommandLineArgs(info.Arguments);
        var entry = args.IndexOf("-jar");
        if (entry < 0 || entry + 2 >= args.Count) throw new InvalidDataException("Java 启动入口参数不完整。");
        var wrapper = args[entry + 1];
        args.RemoveRange(entry, 2);
        WriteArguments(info, args, entry, wrapper);
    }

    internal static void EncodeInstallerProcess(ProcessStartInfo info, string wrapper, int javaMajor)
    {
        var args = info.ArgumentList.ToList();
        var entry = args.IndexOf("-cp") + 2;
        if (javaMajor >= 9)
        {
            args.Insert(0, OpenLoader);
            entry++;
        }
        WriteArguments(info, args, entry, wrapper);
    }

    private static void WriteArguments(ProcessStartInfo info, List<string> args, int entry, string wrapper)
    {
        // With -jar, Java ignores -cp. Send the real classpath through the same ASCII transport as game arguments.
        var classpath = "";
        var output = new List<string>(args.Count + 3);
        for (var i = 0; i < entry; i++)
        {
            if (args[i] is "-cp" or "-classpath" or "--class-path" && i + 1 < entry)
                classpath = args[++i];
            else
                output.Add(args[i]);
        }
        if (classpath.Length == 0 || entry >= args.Count) throw new InvalidDataException("Java 类路径或启动入口为空。");
        // Keep large modpack classpaths below the Windows command line limit. Only the
        // classpath is moved to the environment, which does not require a temporary file.
        var encodedClasspath = Encode(classpath);
        var classpathArgument = encodedClasspath;
        if (OperatingSystem.IsWindows() && encodedClasspath.Length > ClasspathChunkSize)
        {
            var chunks = 0;
            for (var offset = 0; offset < encodedClasspath.Length; offset += ClasspathChunkSize)
            {
                var name = ClasspathVariablePrefix + chunks.ToString(System.Globalization.CultureInfo.InvariantCulture);
                info.Environment[name] = encodedClasspath.Substring(offset, Math.Min(ClasspathChunkSize, encodedClasspath.Length - offset));
                chunks++;
            }
            classpathArgument = "!" + chunks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        output.AddRange(["-jar", wrapper, classpathArgument]);
        for (var i = entry; i < args.Count; i++) output.Add(Encode(args[i]));
        info.Arguments = "";
        info.ArgumentList.Clear();
        foreach (var arg in output) info.ArgumentList.Add(arg);
    }

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).Replace('+', '-').Replace('/', '_');
}
