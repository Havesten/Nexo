package nexo.fix;

import java.lang.instrument.Instrumentation;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.Base64;

/** Launcher entry point for client and dedicated-server fixes. */
public final class AgentMain {
    public static void premain(String args, Instrumentation instrumentation) {
        if ("lwjgl".equals(args)) {
            instrumentation.addTransformer(new GameTransformer(false, false, false, true));
            return;
        }
        String[] parts = args == null ? new String[0] : args.split(",", -1);
        if (parts.length != 6 && (parts.length != 7 || !"fallback".equals(parts[6])))
            throw new IllegalArgumentException("Invalid Nexo game compatibility options");
        boolean logging = "1".equals(parts[0]);
        boolean input = "1".equals(parts[1]);
        if (logging) {
            System.setProperty("log4j2.formatMsgNoLookups", "true");
            System.setProperty("log4j2.enableJndiLookup", "false");
            System.setProperty("log4j2.enableJndiJms", "false");
            System.setProperty("log4j2.enableJndiContextSelector", "false");
        }
        Path skin = localPath(parts[4]);
        Path cape = localPath(parts[5]);
        boolean textures = (skin != null || cape != null) && parts[2].matches("[A-Za-z0-9_]{1,16}");
        if (textures) {
            try {
                LocalTextures.start(parts[2], "slim".equals(parts[3]), parts.length == 7, skin, cape);
            } catch (java.io.IOException error) {
                System.err.println("[Nexo] Could not load local textures: " + error.getClass().getSimpleName());
                textures = false;
            }
        }
        instrumentation.addTransformer(new GameTransformer(logging, input, textures, false));
    }

    private static Path localPath(String encoded) {
        if (encoded.isEmpty()) return null;
        String value = new String(Base64.getUrlDecoder().decode(encoded), StandardCharsets.UTF_8);
        Path path = Paths.get(value);
        if (!path.isAbsolute() || !value.endsWith(".png") || value.startsWith("\\\\") || value.startsWith("//"))
            throw new IllegalArgumentException("Expected a local PNG path");
        return path;
    }
}
