package nexo.install;

import java.io.*;
import java.lang.reflect.*;
import java.nio.file.Path;
import java.util.*;
import java.util.function.Predicate;

/**
 * Java 8 entry point for the client action bundled with an installer.
 * This class has no compile-time dependency on any loader. All libraries
 * (including the mapping converter) come from that installer's own profile.
 */
public final class LoaderBridge {
    private static final String INSTALLER = "net.minecraftforge.installer.";

    public static void main(String[] args) throws Throwable {
        try {
            if ("convert".equals(args[0])) {
                convert(args[1], args[2], args[3], args[4]);
            } else {
                install(new File(args[1]), new File(args[2]), Boolean.parseBoolean(args[3]));
            }
            System.out.println("NEXO_INSTALL_OK");
        } catch (InvocationTargetException ex) {
            throw ex.getCause();
        } catch (ReflectiveOperationException | LinkageError incompatible) {
            // Let the launcher choose the installer's CLI for other API revisions.
            System.err.println("NEXO_INSTALL_UNSUPPORTED");
            incompatible.printStackTrace();
            System.exit(64);
        }
    }

    private static void convert(String input, String output, String name, String format) throws Exception {
        Class<?> mapping = Class.forName(name + ".srgutils.IMappingFile");
        Class<?> formats = Class.forName(mapping.getName() + "$Format");
        try (InputStream stream = new BufferedInputStream(new FileInputStream(input))) {
            Object value = mapping.getMethod("load", InputStream.class).invoke(null, stream);
            mapping.getMethod("write", Path.class, formats, boolean.class)
                .invoke(value, new File(output).toPath(), formats.getField(format).get(null), false);
        }
    }

    private static void install(File root, File archive, boolean mapped) throws Exception {
        Class.forName(INSTALLER + "SimpleInstaller").getField("headless").setBoolean(null, true);
        Class<?> base = Class.forName(INSTALLER + "json.Install");
        Object profile = Class.forName(INSTALLER + "json.Util").getMethod("loadInstallProfile").invoke(null);
        // The launcher already selected and verified the download sources.
        // Leave the installer's canonical library URLs intact for missing dependencies.
        try {
            Field mirrors = base.getDeclaredField("mirrorList");
            mirrors.setAccessible(true);
            mirrors.set(profile, null);
        } catch (NoSuchFieldException ignored) { }
        if (mapped) {
            Field processors = base.getDeclaredField("processors");
            processors.setAccessible(true);
            List<?> list = (List<?>) processors.get(profile);
            if (list != null) {
                for (Iterator<?> it = list.iterator(); it.hasNext();) {
                    Object step = it.next();
                    String[] args = (String[]) step.getClass().getMethod("getArgs").invoke(step);
                    if (args != null && Arrays.asList(args).contains("DOWNLOAD_MOJMAPS")
                            && Arrays.asList(args).contains("{MOJMAPS}")) it.remove();
                }
            }
        }

        Class<?> callbackType = Class.forName(INSTALLER + "actions.ProgressCallback");
        Object callback = callbackType.getMethod("withOutputs", OutputStream[].class)
            .invoke(null, (Object) new OutputStream[] { System.out });
        Class<?> actionType = Class.forName(INSTALLER + "actions.ClientInstall");
        Constructor<?> ctor;
        try {
            ctor = actionType.getConstructor(profile.getClass(), callbackType);
        } catch (NoSuchMethodException old) {
            ctor = actionType.getConstructor(base, callbackType);
        }
        Object action = ctor.newInstance(profile, callback);
        Predicate<String> all = name -> true;
        Object result;
        try {
            result = actionType.getMethod("run", File.class, Predicate.class, File.class)
                .invoke(action, root, all, archive);
        } catch (NoSuchMethodException twoParameters) {
            try {
                result = actionType.getMethod("run", File.class, File.class).invoke(action, root, archive);
            } catch (NoSuchMethodException legacy) {
                result = actionType.getMethod("run", File.class, Predicate.class).invoke(action, root, all);
            }
        }
        if (!Boolean.TRUE.equals(result)) throw new IOException("Client installation failed.");
    }
}
