package org.lwjgl.input;

// An input-method character has no physical key code in the LWJGL 2 event stream.
public final class Keyboard {
    private static boolean down;
    private static int key;
    private static char text;
    public static void set(boolean state, int code, char character) { down = state; key = code; text = character; }
    public static int getEventKey() { return key; }
    public static char getEventCharacter() { return text; }
    public static boolean getEventKeyState() { return down; }
}
