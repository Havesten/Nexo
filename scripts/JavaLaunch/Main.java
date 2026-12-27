package nexo.launch;

import java.io.File;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.charset.StandardCharsets;
import java.util.Base64;
import java.util.regex.Pattern;

/** Receives an ASCII transport for classpath entries and game arguments. */
public final class Main {
    private static final String CLASSPATH_VARIABLE_PREFIX = "NEXO_JAVA_CLASSPATH_";

    public static void main(String[] args) throws Throwable {
        if (args.length < 2) throw new IllegalArgumentException("Expected classpath and main class");
        String classpath = decodeClasspath(args[0]);
        String mainClass = decode(args[1]);
        ClassLoader loader = ClassLoader.getSystemClassLoader();
        String[] entries = classpath.split(Pattern.quote(File.pathSeparator), -1);
        if (loader instanceof URLClassLoader) {
            Method addUrl = URLClassLoader.class.getDeclaredMethod("addURL", URL.class);
            addUrl.setAccessible(true);
            for (String entry : entries) addUrl.invoke(loader, new File(entry).toURI().toURL());
        } else {
            Class<?> builtin = Class.forName("jdk.internal.loader.BuiltinClassLoader");
            Method append = builtin.getDeclaredMethod("appendClassPath", String.class);
            append.setAccessible(true);
            for (String entry : entries) append.invoke(loader, entry.isEmpty() ? "." : entry);
        }
        System.setProperty("java.class.path", classpath);
        String[] gameArgs = new String[args.length - 2];
        for (int i = 0; i < gameArgs.length; i++) gameArgs[i] = decode(args[i + 2]);
        Thread.currentThread().setContextClassLoader(loader);
        Method main = Class.forName(mainClass, false, loader).getMethod("main", String[].class);
        if (main.getReturnType() != void.class || !java.lang.reflect.Modifier.isStatic(main.getModifiers()))
            throw new NoSuchMethodException(mainClass + ".main must be static and return void");
        try {
            main.invoke(null, (Object) gameArgs);
        } catch (InvocationTargetException error) {
            throw error.getCause();
        }
    }

    private static String decodeClasspath(String argument) {
        if (!argument.startsWith("!")) return decode(argument);
        int count = Integer.parseInt(argument.substring(1));
        if (count < 1) throw new IllegalArgumentException("Invalid classpath chunk count");
        StringBuilder encoded = new StringBuilder();
        for (int i = 0; i < count; i++) {
            String part = System.getenv(CLASSPATH_VARIABLE_PREFIX + i);
            if (part == null || part.isEmpty()) throw new IllegalArgumentException("Missing classpath chunk " + i);
            encoded.append(part);
        }
        return decode(encoded.toString());
    }

    private static String decode(String value) {
        return new String(Base64.getUrlDecoder().decode(value), StandardCharsets.UTF_8);
    }
}
