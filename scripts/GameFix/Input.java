package nexo.fix;

public final class Input {
    public static boolean isPress(boolean pressed, int key, char text) {
        return pressed || (key == 0 && text != 0 && !Character.isISOControl(text));
    }
}
