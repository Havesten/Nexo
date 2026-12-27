package nexo.fix;

import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.URI;
import java.nio.file.Files;
import java.nio.file.LinkOption;
import java.nio.file.Path;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.concurrent.ExecutionException;
import java.util.concurrent.FutureTask;

/** Supplies selected textures to the local game without changing login or remote profile verification. */
public final class LocalTextures {
    private static final String AUTHLIB = "com.mojang.authlib.";
    private static final String PROFILE_TEXTURE = AUTHLIB + "minecraft.MinecraftProfileTexture";
    private static final String EMPTY_TEXTURES = "eyJ0ZXh0dXJlcyI6e319";
    private static final int MAX_BYTES = 4 * 1024 * 1024;
    private static final Object[] PACKED = new Object[32];
    private static int cursor;
    private static volatile LocalTextures active;

    private final String player;
    private final boolean slim, fallback;
    private final String skin, cape;

    private LocalTextures(String player, boolean slim, boolean fallback, String skin, String cape) {
        this.player = player;
        this.slim = slim;
        this.fallback = fallback;
        this.skin = skin;
        this.cape = cape;
    }

    static void start(String player, boolean slim, boolean fallback, Path skin, Path cape) throws IOException {
        byte[] skinBytes = read(skin), capeBytes = read(cape);
        FutureTask<LocalTextures> init = new FutureTask<>(() -> {
            HttpServer server = HttpServer.create(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), 0), 8);
            try {
                String prefix = "http://127.0.0.1:" + server.getAddress().getPort();
                String skinUrl = register(server, prefix, "skin", skinBytes);
                String capeUrl = register(server, prefix, "cape", capeBytes);
                server.start();
                return new LocalTextures(player, slim, fallback, skinUrl, capeUrl);
            } catch (RuntimeException error) {
                server.stop(0);
                throw error;
            }
        });
        // HttpServer's dispatcher inherits the daemon flag from the starting thread.
        Thread thread = new Thread(init, "Nexo local textures");
        thread.setDaemon(true);
        thread.start();
        try {
            active = init.get();
        } catch (InterruptedException error) {
            Thread.currentThread().interrupt();
            throw new IOException(error);
        } catch (ExecutionException error) {
            throw new IOException(error.getCause());
        }
    }

    private static byte[] read(Path path) throws IOException {
        if (path == null) return null;
        if (!Files.isRegularFile(path, LinkOption.NOFOLLOW_LINKS) || Files.isSymbolicLink(path.getParent()))
            throw new IOException("Expected a regular local file");
        try (InputStream input = Files.newInputStream(path, LinkOption.NOFOLLOW_LINKS);
             ByteArrayOutputStream output = new ByteArrayOutputStream()) {
            byte[] buffer = new byte[8192];
            for (int size; (size = input.read(buffer)) >= 0;) {
                if (output.size() + size > MAX_BYTES) throw new IOException("Texture is too large");
                output.write(buffer, 0, size);
            }
            return output.toByteArray();
        }
    }

    private static String register(HttpServer server, String prefix, String kind, byte[] data) {
        if (data == null) return null;
        String route = "/" + kind + "/" + hash(data) + ".png";
        server.createContext(route, exchange -> serve(exchange, route, data));
        return prefix + route;
    }

    private static String hash(byte[] data) {
        try {
            StringBuilder hex = new StringBuilder(64);
            for (byte value : MessageDigest.getInstance("SHA-256").digest(data)) {
                hex.append(Character.forDigit((value >>> 4) & 15, 16));
                hex.append(Character.forDigit(value & 15, 16));
            }
            return hex.toString();
        } catch (NoSuchAlgorithmException error) {
            throw new IllegalStateException(error);
        }
    }

    private static void serve(HttpExchange exchange, String route, byte[] data) throws IOException {
        try {
            if (!route.equals(exchange.getRequestURI().getRawPath()) || !"GET".equals(exchange.getRequestMethod())) {
                exchange.sendResponseHeaders(404, -1);
                return;
            }
            exchange.getResponseHeaders().set("Content-Type", "image/png");
            exchange.sendResponseHeaders(200, data.length);
            exchange.getResponseBody().write(data);
        } finally {
            exchange.close();
        }
    }

    public static Object mergeLegacy(Object original, Object profile, Object service) {
        LocalTextures config = active;
        if (config == null || !config.matches(profile)) return original;
        try {
            ClassLoader loader = service.getClass().getClassLoader();
            Map<Object, Object> result = new LinkedHashMap<>();
            if (original instanceof Map) result.putAll((Map<?, ?>) original);
            Object skinKey = constant(loader, PROFILE_TEXTURE + "$Type", "SKIN");
            Object capeKey = constant(loader, PROFILE_TEXTURE + "$Type", "CAPE");
            Object skin = config.texture(loader, result.get(skinKey), false);
            Object cape = config.texture(loader, result.get(capeKey), true);
            if (skin != null) result.put(skinKey, skin);
            if (cape != null) result.put(capeKey, cape);
            return result;
        } catch (ReflectiveOperationException | LinkageError | RuntimeException error) {
            return original;
        }
    }

    public static Object markProfile(Object original, Object profile, Object service) {
        LocalTextures config = active;
        if (config == null || !config.matches(profile)) return original;
        try {
            ClassLoader loader = service.getClass().getClassLoader();
            Class<?> type = Class.forName(AUTHLIB + "properties.Property", false, loader);
            String value = original == null ? EMPTY_TEXTURES : (String) property(original, "value", "getValue");
            String signature = original == null ? null : (String) property(original, "signature", "getSignature");
            Object copy = type.getConstructor(String.class, String.class, String.class).newInstance("textures", value, signature);
            synchronized (PACKED) {
                PACKED[cursor] = copy;
                cursor = (cursor + 1) % PACKED.length;
            }
            return copy;
        } catch (ReflectiveOperationException | LinkageError | RuntimeException error) {
            return original;
        }
    }

    public static Object mergeModern(Object original, Object packed, Object service) {
        LocalTextures config = active;
        if (config == null || original == null || !isLocalProperty(packed)) return original;
        try {
            ClassLoader loader = service.getClass().getClassLoader();
            Class<?> type = original.getClass();
            Class<?> textureType = Class.forName(PROFILE_TEXTURE, false, loader);
            Class<?> signatureType = Class.forName(AUTHLIB + "SignatureState", false, loader);
            Object skin = config.texture(loader, type.getMethod("skin").invoke(original), false);
            Object cape = config.texture(loader, type.getMethod("cape").invoke(original), true);
            Object elytra = type.getMethod("elytra").invoke(original);
            Object signature = type.getMethod("signatureState").invoke(original);
            return type.getConstructor(textureType, textureType, textureType, signatureType).newInstance(skin, cape, elytra, signature);
        } catch (ReflectiveOperationException | LinkageError | RuntimeException error) {
            return original;
        }
    }

    private static boolean isLocalProperty(Object packed) {
        if (packed == null) return false;
        synchronized (PACKED) {
            for (Object property : PACKED) if (property == packed) return true;
            return false;
        }
    }

    private boolean matches(Object profile) {
        if (profile == null) return false;
        try {
            return player.equalsIgnoreCase((String) property(profile, "name", "getName"));
        } catch (ReflectiveOperationException | LinkageError | RuntimeException error) {
            return false;
        }
    }

    private Object texture(ClassLoader loader, Object current, boolean isCape) throws ReflectiveOperationException {
        String url = isCape ? cape : skin;
        if (url == null || fallback && current != null) return current;
        Class<?> type = Class.forName(PROFILE_TEXTURE, false, loader);
        Map<String, String> meta = !isCape && slim ? Collections.singletonMap("model", "slim") : Collections.emptyMap();
        return type.getConstructor(String.class, Map.class).newInstance(url, meta);
    }

    private static Object property(Object value, String accessor, String legacy) throws ReflectiveOperationException {
        try {
            return value.getClass().getMethod(accessor).invoke(value);
        } catch (NoSuchMethodException unavailable) {
            return value.getClass().getMethod(legacy).invoke(value);
        }
    }

    private static Object constant(ClassLoader loader, String type, String name) throws ReflectiveOperationException {
        return Class.forName(type, false, loader).getField(name).get(null);
    }

    public static String legacyUrl(String url) {
        LocalTextures config = active;
        if (config == null || url == null || !(url.startsWith("https://") || url.startsWith("http://"))) return url;
        try {
            URI uri = URI.create(url);
            String host = uri.getHost();
            if (!"skins.minecraft.net".equalsIgnoreCase(host) && !"s3.amazonaws.com".equalsIgnoreCase(host) &&
                !"www.minecraft.net".equalsIgnoreCase(host) && !"minecraft.net".equalsIgnoreCase(host)) return url;
            String path = uri.getPath();
            if (path.startsWith("/MinecraftSkins/") || path.startsWith("/MinecraftCloaks/")) {
                boolean cloak = path.startsWith("/MinecraftCloaks/");
                String name = path.substring(path.indexOf('/', 1) + 1);
                if ((config.player + ".png").equalsIgnoreCase(name)) {
                    String local = cloak ? config.cape : config.skin;
                    if (local != null) return local;
                }
            }
        } catch (IllegalArgumentException ignored) {
            // A malformed URL is handled by the game's URL constructor.
        }
        return url;
    }
}
