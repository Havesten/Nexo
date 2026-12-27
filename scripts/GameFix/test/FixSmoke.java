import cn.cubk.launcheragent.AgentMain;
import cn.cubk.launcheragent.hook.LegacyHooks;
import cn.cubk.launcheragent.skin.SkinService;
import cn.cubk.launcheragent.skin.TextureSet;
import org.lwjgl.input.Keyboard;

import javax.imageio.ImageIO;
import java.awt.image.BufferedImage;
import java.io.File;
import java.net.*;
import java.util.UUID;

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
        require(Boolean.getBoolean("log4j2.formatMsgNoLookups"), "Log formatting mitigation");
        require("false".equals(System.getProperty("log4j2.enableJndiLookup")), "Lookup disabled");
        Keyboard.set(false, 0, '中');
        require(Keyboard.getEventKeyState(), "Missing input-method key event");
        Keyboard.set(false, 28, '\n');
        require(!Keyboard.getEventKeyState(), "Physical release changed");
        Keyboard.set(true, 28, '\n');
        require(Keyboard.getEventKeyState(), "Physical press changed");
        String mode = args.length == 3 ? "FALLBACK" : "OVERRIDE";
        require(mode.equals(AgentMain.config().skinMode.name()), "Incorrect appearance mode");
        UUID id = UUID.randomUUID();
        require(SkinService.appliesTo("Player", id), "Player must receive the local appearance");
        require(!SkinService.appliesTo("Another", UUID.randomUUID()), "Another player was affected");
        ImageIO.write(new BufferedImage(64, 64, BufferedImage.TYPE_INT_ARGB), "png", new File(args[0]));
        ImageIO.write(new BufferedImage(64, 32, BufferedImage.TYPE_INT_ARGB), "png", new File(args[1]));
        TextureSet textures = SkinService.get().resolve("Player", id, true);
        require(textures.skin != null && textures.skin.slim && textures.cape != null, "Skin, cape or slim model missing");
        checkTexture(textures.skin.url, 64);
        checkTexture(textures.cape.url, 32);
        checkTexture(LegacyHooks.mapUrl("https://skins.minecraft.net/MinecraftSkins/Player.png"), 64);
        System.out.println("PASS " + mode + " Chinese character, keyboard press/release, Log4j flags, self-only skin, cape and legacy mapping");
        System.exit(0);
    }
}
