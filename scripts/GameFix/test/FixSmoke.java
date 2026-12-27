import nexo.fix.LocalTextures;
import org.lwjgl.input.Keyboard;

import javax.imageio.ImageIO;
import java.awt.image.BufferedImage;
import java.io.File;
import java.net.*;
import java.util.Collections;
import java.util.Map;

public final class FixSmoke {
    private static void require(boolean passed, String message) {
        if (!passed) throw new AssertionError(message);
    }

    private static void checkTexture(String value, int height) throws Exception {
        URL url = new URL(value);
        require(url.getProtocol().equals("http") && InetAddress.getByName(url.getHost()).isLoopbackAddress(),
            "Expected an isolated local texture");
        URLConnection connection = url.openConnection(Proxy.NO_PROXY);
        connection.setConnectTimeout(2000);
        connection.setReadTimeout(3000);
        try (java.io.InputStream stream = connection.getInputStream()) {
            BufferedImage image = ImageIO.read(stream);
            require(image != null && image.getWidth() == 64 && image.getHeight() == height, "Texture dimensions");
        }
    }

    public static void main(String[] args) throws Exception {
        if (args[0].equals("create")) {
            ImageIO.write(new BufferedImage(64, 64, BufferedImage.TYPE_INT_ARGB), "png", new File(args[1]));
            ImageIO.write(new BufferedImage(64, 32, BufferedImage.TYPE_INT_ARGB), "png", new File(args[2]));
            return;
        }
        require(Boolean.getBoolean("log4j2.formatMsgNoLookups"), "Log formatting mitigation");
        require("false".equals(System.getProperty("log4j2.enableJndiLookup")), "Lookup disabled");
        require(new org.apache.logging.log4j.core.lookup.JndiLookup().lookup("local-fixture") == null, "JNDI lookup was not patched");
        Keyboard.set(false, 0, '中');
        require(Keyboard.getEventKeyState(), "Missing input-method key event");
        Keyboard.set(false, 28, '\n');
        require(!Keyboard.getEventKeyState(), "Physical release changed");
        Keyboard.set(true, 28, '\n');
        require(Keyboard.getEventKeyState(), "Physical press changed");
        Keyboard.set(false, 0, '\0');
        require(!Keyboard.getEventKeyState(), "Empty event was turned into a press");

        boolean fallback = args[0].equals("fallback");
        com.mojang.authlib.yggdrasil.YggdrasilMinecraftSessionService service = new com.mojang.authlib.yggdrasil.YggdrasilMinecraftSessionService();
        com.mojang.authlib.GameProfile player = new com.mojang.authlib.GameProfile("Player");
        com.mojang.authlib.GameProfile other = new com.mojang.authlib.GameProfile("Another");
        com.mojang.authlib.minecraft.MinecraftProfileTexture original = service.getTextures(other, false).values().iterator().next();
        Map<com.mojang.authlib.minecraft.MinecraftProfileTexture.Type, com.mojang.authlib.minecraft.MinecraftProfileTexture> result = service.getTextures(player, true);
        com.mojang.authlib.minecraft.MinecraftProfileTexture skin = result.get(com.mojang.authlib.minecraft.MinecraftProfileTexture.Type.SKIN);
        com.mojang.authlib.minecraft.MinecraftProfileTexture cape = result.get(com.mojang.authlib.minecraft.MinecraftProfileTexture.Type.CAPE);
        if (fallback) require(skin == original, "Existing skin was replaced in fallback mode");
        else {
            require("slim".equals(skin.getMetadata("model")), "Slim model missing");
            checkTexture(skin.getUrl(), 64);
        }
        checkTexture(cape.getUrl(), 32);
        require(service.getTextures(other, false).size() == 1, "Another player's profile was modified");
        checkTexture(new net.minecraft.Fixture().skin("Player").toString(), 64);
        require(new net.minecraft.Fixture().skin("Another").getHost().equals("skins.minecraft.net"), "Another player's URL was modified");
        System.out.println("PASS " + args[0] + " keyboard, JNDI protection, skin, cape and legacy URL");
    }
}
