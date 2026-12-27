package net.minecraft;

import java.net.MalformedURLException;
import java.net.URL;

public final class Fixture {
    public URL skin(String name) throws MalformedURLException {
        return new URL("https://skins.minecraft.net/MinecraftSkins/" + name + ".png");
    }
}
