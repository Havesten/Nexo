package com.mojang.authlib.yggdrasil;

import java.util.Collections;
import java.util.Map;
import com.mojang.authlib.GameProfile;
import com.mojang.authlib.minecraft.MinecraftProfileTexture;

public final class YggdrasilMinecraftSessionService {
    private static final MinecraftProfileTexture ORIGINAL = new MinecraftProfileTexture("https://textures.minecraft.net/example", Collections.emptyMap());

    public Map<MinecraftProfileTexture.Type, MinecraftProfileTexture> getTextures(GameProfile profile, boolean secure) {
        return Collections.singletonMap(MinecraftProfileTexture.Type.SKIN, ORIGINAL);
    }
}
