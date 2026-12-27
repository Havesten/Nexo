package cn.cubk.launcheragent;

import cn.cubk.launcheragent.transform.AgentTransformer;
import cn.cubk.launcheragent.transform.ClassPatch;
import cn.cubk.launcheragent.transform.patch.*;
import java.io.File;
import java.lang.instrument.Instrumentation;
import java.nio.charset.StandardCharsets;
import java.util.*;

/** The launcher passes two flags, a player name, a model, local asset paths and an optional fallback flag.
 * No configuration files, system property overrides or network login hooks. */
public final class AgentMain {
    private static volatile AgentConfig config;
    public static AgentConfig config() { return config; }

    private static String local(String encoded) {
        if (encoded.isEmpty()) return "";
        String path = new String(Base64.getUrlDecoder().decode(encoded), StandardCharsets.UTF_8);
        if (!new File(path).isAbsolute() || !path.endsWith(".png") || path.startsWith("\\\\")
                || path.startsWith("//") || path.contains("://")) throw new IllegalArgumentException("Invalid local texture");
        return path;
    }

    public static void premain(String args, Instrumentation inst) {
        String[] p = args.split(",", -1);
        if (p.length != 6 && (p.length != 7 || !"fallback".equals(p[6]))) throw new IllegalArgumentException("Invalid fix options");
        boolean protect = "1".equals(p[0]);
        boolean input = "1".equals(p[1]);
        String skin = local(p[4]), cape = local(p[5]);
        boolean textures = (!skin.isEmpty() || !cape.isEmpty()) && p[2].matches("[a-zA-Z0-9_]{1,16}");
        Map<String,String> values = new HashMap<>();
        values.put("log4j.enabled", Boolean.toString(protect));
        values.put("input.enabled", Boolean.toString(input));
        values.put("lan.enabled", "false");
        values.put("lan.offlineJoin", "false");
        values.put("lwjgl.unsafe", "false");
        values.put("skin.authlib", Boolean.toString(textures));
        values.put("skin.legacy", Boolean.toString(textures));
        values.put("skin.scope", "self");
        values.put("skin.username", p[2]);
        values.put("skin.trusted", "false");
        values.put("skin.sources", "template");
        values.put("skin.mode", p.length == 7 ? "fallback" : "override");
        values.put("skin.template.model", "slim".equals(p[3]) ? "slim" : "default");
        values.put("skin.template.skin", skin);
        values.put("skin.template.cape", cape);
        config = AgentConfig.of(values);
        List<ClassPatch> patches = new ArrayList<>();
        if (protect) {
            System.setProperty("log4j2.formatMsgNoLookups", "true");
            System.setProperty("log4j2.enableJndiLookup", "false");
            System.setProperty("log4j2.enableJndiJms", "false");
            System.setProperty("log4j2.enableJndiContextSelector", "false");
            patches.add(new Log4jPatch());
        }
        if (input) patches.add(new LwjglInputPatch());
        if (textures) {
            patches.add(new AuthlibPatch());
            patches.add(new LegacySkinUrlPatch());
        }
        inst.addTransformer(new AgentTransformer(patches, ""), false);
    }
}
