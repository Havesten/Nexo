package com.mojang.authlib.minecraft;

import java.util.Map;

public final class MinecraftProfileTexture {
    public enum Type { SKIN, CAPE }

    private final String url;
    private final Map<String, String> metadata;

    public MinecraftProfileTexture(String url, Map<String, String> metadata) {
        this.url = url;
        this.metadata = metadata;
    }

    public String getUrl() { return url; }
    public String getMetadata(String key) { return metadata.get(key); }
}
