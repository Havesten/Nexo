package cn.cubk.launcheragent.hook;

import java.util.function.BiFunction;

/** Only these callbacks are reachable from the four selected game fixes. */
public final class Bridge implements BiFunction<String,Object[],Object> {
    public static final Bridge INSTANCE = new Bridge();
    public Object apply(String key, Object[] a) {
        try {
            switch (key) {
                case "skin.getTextures": return SkinHooks.getTextures(a[0], a[1], (Boolean)a[2]);
                case "skin.getPackedTextures": return SkinHooks.getPackedTextures(a[0], a[1]);
                case "skin.unpackTextures": return SkinHooks.unpackTextures(a[0], a[1]);
                case "skin.textureHash": return SkinHooks.textureHash((String)a[0]);
                case "legacy.mapUrl": return LegacyHooks.mapUrl((String)a[0]);
                case "input.keyState": return InputHooks.keyState((Boolean)a[0], (Integer)a[1], (Character)a[2]);
                default: return null;
            }
        } catch (Exception e) {
            return key.startsWith("skin.") ? null : a[0];
        }
    }
}
