package nexo.fix;

import java.lang.instrument.ClassFileTransformer;
import java.security.ProtectionDomain;
import java.util.Arrays;
import nexo.fix.asm.ClassReader;
import nexo.fix.asm.ClassVisitor;
import nexo.fix.asm.ClassWriter;
import nexo.fix.asm.MethodVisitor;
import nexo.fix.asm.Type;
import static nexo.fix.asm.Opcodes.*;

final class GameTransformer implements ClassFileTransformer {
    private static final String KEYBOARD = "org/lwjgl/input/Keyboard";
    private static final String MEMORY = "org/lwjgl/system/MemoryUtil";
    private static final String UNSAFE = "jdk/internal/misc/Unsafe";
    private static final String TEXTURES = "nexo/fix/LocalTextures";
    private static final String AUTHLIB = "com/mojang/authlib/";
    private static final String PROFILE = "L" + AUTHLIB + "GameProfile;";
    private static final String PROPERTY = "L" + AUTHLIB + "properties/Property;";
    private static final String TEXTURE_SET = "L" + AUTHLIB + "minecraft/MinecraftProfileTextures;";
    private static final String LOG4J = "org/apache/logging/log4j/core/";
    private static final String[] MEMORY_TYPES = {"Byte", "Short", "Int", "Long", "Float", "Double", "Address"};
    private static final String MEMORY_SIGNATURES = "BSIJFDJ";

    private final boolean logging, input, textures, memory;

    GameTransformer(boolean logging, boolean input, boolean textures, boolean memory) {
        this.logging = logging;
        this.input = input;
        this.textures = textures;
        this.memory = memory;
    }

    @Override public byte[] transform(ClassLoader loader, String name, Class<?> previous,
        ProtectionDomain domain, byte[] bytes) {
        if (loader == null || name == null) return null;
        boolean keyboard = input && KEYBOARD.equals(name);
        boolean disableJndi = logging && (name.equals(LOG4J + "lookup/JndiLookup") || name.equals(LOG4J + "net/JndiManager"));
        boolean authlib = textures && name.equals(AUTHLIB + "yggdrasil/YggdrasilMinecraftSessionService");
        boolean lwjgl = memory && MEMORY.equals(name);
        // Pre-package Minecraft builds use short class names in the default package.
        boolean oldUrl = textures && (name.startsWith("net/minecraft/") || name.matches("[a-z]{1,4}"));
        if (!keyboard && !disableJndi && !authlib && !lwjgl && !oldUrl) return null;
        try {
            ClassReader reader = new ClassReader(bytes);
            ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
            boolean[] changed = {false};
            reader.accept(new ClassVisitor(ASM9, writer) {
                @Override public MethodVisitor visitMethod(int access, String method, String desc, String signature, String[] exceptions) {
                    MethodVisitor target = super.visitMethod(access, method, desc, signature, exceptions);
                    if ((access & (ACC_ABSTRACT | ACC_NATIVE)) != 0) return target;
                    if (keyboard && method.equals("getEventKeyState") && desc.equals("()Z") && (access & ACC_STATIC) != 0)
                        return keyboardState(target, changed);
                    if (disableJndi && method.equals("lookup")) {
                        Type type = Type.getReturnType(desc);
                        if (type.getSort() == Type.OBJECT || type.getSort() == Type.ARRAY)
                            return replaceCode(target, changed, code -> {
                                code.visitInsn(ACONST_NULL);
                                code.visitInsn(ARETURN);
                            });
                    }
                    if (lwjgl && (access & ACC_STATIC) != 0) {
                        MethodVisitor optimized = memoryAccess(target, method, desc, changed);
                        if (optimized != target) return optimized;
                    }
                    if (authlib && (access & ACC_STATIC) == 0) {
                        if (method.equals("getTextures") && desc.equals("(" + PROFILE + "Z)Ljava/util/Map;"))
                            return textureResult(target, "mergeLegacy", "java/util/Map", changed);
                        if (method.equals("getPackedTextures") && desc.equals("(" + PROFILE + ")" + PROPERTY))
                            return textureResult(target, "markProfile", AUTHLIB + "properties/Property", changed);
                        if (method.equals("unpackTextures") && desc.equals("(" + PROPERTY + ")" + TEXTURE_SET))
                            return textureResult(target, "mergeModern", AUTHLIB + "minecraft/MinecraftProfileTextures", changed);
                    }
                    return oldUrl ? legacyUrls(target, changed) : target;
                }
            }, 0);
            return changed[0] ? writer.toByteArray() : null;
        } catch (RuntimeException error) {
            System.err.println("[Nexo] Could not apply compatibility patch to " + name + ": " + error.getClass().getSimpleName());
            return null;
        }
    }

    private static MethodVisitor keyboardState(MethodVisitor target, boolean[] changed) {
        return new MethodVisitor(ASM9, target) {
            @Override public void visitInsn(int opcode) {
                if (opcode == IRETURN) {
                    changed[0] = true;
                    super.visitMethodInsn(INVOKESTATIC, KEYBOARD, "getEventKey", "()I", false);
                    super.visitMethodInsn(INVOKESTATIC, KEYBOARD, "getEventCharacter", "()C", false);
                    super.visitMethodInsn(INVOKESTATIC, "nexo/fix/Input", "isPress", "(ZIC)Z", false);
                }
                super.visitInsn(opcode);
            }
        };
    }

    private static MethodVisitor textureResult(MethodVisitor target, String hook, String result, boolean[] changed) {
        return new MethodVisitor(ASM9, target) {
            @Override public void visitInsn(int opcode) {
                if (opcode == ARETURN) {
                    changed[0] = true;
                    super.visitVarInsn(ALOAD, 1);
                    super.visitVarInsn(ALOAD, 0);
                    super.visitMethodInsn(INVOKESTATIC, TEXTURES, hook,
                        "(Ljava/lang/Object;Ljava/lang/Object;Ljava/lang/Object;)Ljava/lang/Object;", false);
                    super.visitTypeInsn(CHECKCAST, result);
                }
                super.visitInsn(opcode);
            }
        };
    }

    private static MethodVisitor legacyUrls(MethodVisitor target, boolean[] changed) {
        return new MethodVisitor(ASM9, target) {
            @Override public void visitMethodInsn(int opcode, String owner, String name, String desc, boolean itf) {
                if (opcode == INVOKESPECIAL && owner.equals("java/net/URL") && name.equals("<init>") && desc.equals("(Ljava/lang/String;)V")) {
                    changed[0] = true;
                    super.visitMethodInsn(INVOKESTATIC, TEXTURES, "legacyUrl", "(Ljava/lang/String;)Ljava/lang/String;", false);
                }
                super.visitMethodInsn(opcode, owner, name, desc, itf);
            }
        };
    }

    private static MethodVisitor memoryAccess(MethodVisitor target, String name, String desc, boolean[] changed) {
        boolean get = name.startsWith("memGet");
        if (!get && !name.startsWith("memPut")) return target;
        String type = name.substring(6);
        int index = Arrays.asList(MEMORY_TYPES).indexOf(type);
        if (index < 0) return target;
        char value = MEMORY_SIGNATURES.charAt(index);
        if (!desc.equals(get ? "(J)" + value : "(J" + value + ")V")) return target;
        return replaceCode(target, changed, code -> {
            code.visitMethodInsn(INVOKESTATIC, UNSAFE, "getUnsafe", "()L" + UNSAFE + ";", false);
            code.visitVarInsn(LLOAD, 0);
            Type valueType = Type.getType(String.valueOf(value));
            if (!get) code.visitVarInsn(valueType.getOpcode(ILOAD), 2);
            code.visitMethodInsn(INVOKEVIRTUAL, UNSAFE, (get ? "get" : "put") + type, desc, false);
            code.visitInsn(get ? valueType.getOpcode(IRETURN) : RETURN);
        });
    }

    private interface Body { void write(MethodVisitor target); }

    private static MethodVisitor replaceCode(MethodVisitor target, boolean[] changed, Body body) {
        // Forward method metadata. Drop only the old Code attribute and its nested attributes.
        changed[0] = true;
        return new MethodVisitor(ASM9, target) {
            @Override public void visitCode() { mv = null; }
            @Override public void visitEnd() {
                target.visitCode();
                body.write(target);
                target.visitMaxs(0, 0);
                target.visitEnd();
            }
        };
    }
}
