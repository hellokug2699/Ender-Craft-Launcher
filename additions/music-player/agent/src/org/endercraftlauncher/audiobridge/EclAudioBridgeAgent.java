// SPDX-License-Identifier: GPL-3.0-only
package org.endercraftlauncher.audiobridge;

import java.io.BufferedReader;
import java.io.BufferedWriter;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.lang.instrument.Instrumentation;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * ECL Minecraft Audio Bridge Java Agent (ADR 0067).
 *
 * <p>Built for multiple Java runtime targets (Java 8, Java 17, Java 21, Java 25, and universal MR-JAR)
 * and adapted across Minecraft versions (1.7.10 through 1.21.x and 26.1+) and loaders
 * (Vanilla, Fabric, Forge, NeoForge, Cleanroom).
 *
 * <p>Connects only to the loopback ECL Core control port with a per-session random token and
 * executes only minimal MUSIC category volume commands (0.0 / 1.0 / RESTORE / STATUS / SHUTDOWN).
 * Never touches options.txt directly and never modifies non-MUSIC sound categories.
 */
public final class EclAudioBridgeAgent {
    private static final AtomicBoolean STARTED = new AtomicBoolean(false);

    private EclAudioBridgeAgent() {
    }

    public static void premain(String agentArgs, Instrumentation instrumentation) {
        if (!STARTED.compareAndSet(false, true)) {
            return;
        }

        Map<String, String> params = parseArgs(agentArgs);
        String portText = params.get("port");
        String token = params.get("token");
        String instanceId = params.get("instance");
        if (portText == null || token == null || token.isEmpty() || instanceId == null || instanceId.isEmpty()) {
            return;
        }

        final int port;
        try {
            port = Integer.parseInt(portText);
            if (port <= 0 || port > 65535) {
                return;
            }
        } catch (NumberFormatException ignored) {
            return;
        }

        final String mcVersion = params.get("mc") == null ? "" : params.get("mc");
        final String loader = params.get("loader") == null ? "vanilla" : params.get("loader").toLowerCase(Locale.ROOT);
        final String profile = params.get("profile") == null ? "auto" : params.get("profile").toLowerCase(Locale.ROOT);
        final String variant = params.get("variant") == null ? "universal" : params.get("variant");

        final MinecraftVolumeAdapter adapter = new MinecraftVolumeAdapter(
            instrumentation, mcVersion, loader, profile, variant);

        Runtime.getRuntime().addShutdownHook(new Thread(new Runnable() {
            @Override
            public void run() {
                adapter.restoreOriginalVolume();
            }
        }, "ecl-audio-bridge-cleanup"));

        Thread worker = new Thread(new Runnable() {
            @Override
            public void run() {
                runControlLoop(port, token, instanceId, adapter);
            }
        }, "ecl-audio-bridge");
        worker.setDaemon(true);
        worker.start();
    }

    private static void runControlLoop(int port, String token, String instanceId, MinecraftVolumeAdapter adapter) {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress("127.0.0.1", port), 5000);
            BufferedWriter writer = new BufferedWriter(new OutputStreamWriter(socket.getOutputStream(), StandardCharsets.UTF_8));
            BufferedReader reader = new BufferedReader(new InputStreamReader(socket.getInputStream(), StandardCharsets.UTF_8));

            writer.write("AUTH " + token + " " + instanceId);
            writer.newLine();
            writer.flush();

            String line;
            while ((line = reader.readLine()) != null) {
                String trimmed = line.trim();
                if (trimmed.isEmpty()) {
                    continue;
                }

                if ("RESTORE".equals(trimmed)) {
                    String status = adapter.restoreOriginalVolume();
                    sendStatus(writer, status);
                } else if ("STATUS".equals(trimmed)) {
                    sendStatus(writer, adapter.getStatus());
                } else if ("SHUTDOWN".equals(trimmed)) {
                    adapter.restoreOriginalVolume();
                    sendStatus(writer, "shutdown");
                    break;
                } else if (trimmed.startsWith("SET_MUSIC_VOLUME ")) {
                    float volume = parseVolume(trimmed.substring("SET_MUSIC_VOLUME ".length()).trim());
                    String status = adapter.setMusicVolume(volume, true);
                    sendStatus(writer, status);
                } else {
                    sendStatus(writer, "unknown_command");
                }
            }
            adapter.restoreOriginalVolume();
        } catch (Throwable ignored) {
            // Fault isolation (ADR 0067 §7): bridge errors never crash or terminate Minecraft.
            adapter.restoreOriginalVolume();
        }
    }

    private static float parseVolume(String raw) {
        try {
            float parsed = Float.parseFloat(raw);
            if (Float.isNaN(parsed) || Float.isInfinite(parsed)) {
                return 1.0f;
            }
            return parsed <= 0.0f ? 0.0f : 1.0f;
        } catch (NumberFormatException ignored) {
            return 1.0f;
        }
    }

    private static void sendStatus(BufferedWriter writer, String status) {
        try {
            writer.write("STATUS " + status);
            writer.newLine();
            writer.flush();
        } catch (Throwable ignored) {
        }
    }

    private static Map<String, String> parseArgs(String agentArgs) {
        Map<String, String> result = new HashMap<String, String>();
        if (agentArgs == null || agentArgs.trim().isEmpty()) {
            return result;
        }
        String[] parts = agentArgs.split(";");
        for (String part : parts) {
            int eq = part.indexOf('=');
            if (eq > 0 && eq < part.length() - 1) {
                result.put(part.substring(0, eq).trim().toLowerCase(Locale.ROOT), part.substring(eq + 1).trim());
            }
        }
        return result;
    }

    /**
     * Multi-era, loader-aware reflection adapter targeting only the Minecraft MUSIC sound category.
     *
     * <p>Handles:
     * <ul>
     *   <li>Minecraft 1.7.10 – 1.18.2 &amp; Cleanroom 1.12.2: float volume getters/setters on GameSettings/Options
     *       (MCP / Legacy SRG / Modern SRG / Fabric Intermediary / Mojang).</li>
     *   <li>Minecraft 1.19 – 1.21.x &amp; 26.1+ (unobfuscated): OptionInstance&lt;Double&gt; via
     *       getSoundSourceOptionInstance / getSoundVolumeOption / soundSourceVolumes map, plus SoundManager sync.</li>
     *   <li>Custom ModLoader ClassLoaders (KnotClassLoader, ModuleClassLoader, TransformingClassLoader,
     *       LaunchClassLoader) discovered through Instrumentation.getAllLoadedClasses() + JPMS module opening.</li>
     * </ul>
     */
    static final class MinecraftVolumeAdapter {
        private static final String[] MOJANG_FIRST_CLIENT_CLASSES = new String[] {
            "net.minecraft.client.Minecraft",
            "net.minecraft.class_310",
            "org.endercraftlauncher.audiobridge.TestMinecraftClient"
        };

        private static final String[] FABRIC_FIRST_CLIENT_CLASSES = new String[] {
            "net.minecraft.class_310",
            "net.minecraft.client.Minecraft",
            "org.endercraftlauncher.audiobridge.TestMinecraftClient"
        };

        private static final String[] INSTANCE_METHODS = new String[] {
            "getInstance",
            "getMinecraft",
            "func_71410_x",
            "m_91087_",
            "method_1551"
        };

        private static final String[] OPTIONS_FIELDS = new String[] {
            "options",
            "gameSettings",
            "field_71474_y",
            "f_91066_",
            "field_1690"
        };

        private static final String[] SOUND_MANAGER_METHODS = new String[] {
            "getSoundManager",
            "getSoundHandler",
            "func_147118_V",
            "m_91106_",
            "method_1483"
        };

        private static final String[] CATEGORY_ENUMS = new String[] {
            "net.minecraft.sounds.SoundSource",
            "net.minecraft.class_3419",
            "net.minecraft.util.SoundCategory",
            "net.minecraft.client.audio.SoundCategory",
            "org.endercraftlauncher.audiobridge.TestSoundCategory"
        };

        // Minecraft 1.19+ / 1.20 / 1.21 / 26.1+ OptionInstance<Double> APIs
        private static final String[] OPTION_INSTANCE_METHODS = new String[] {
            "getSoundSourceOptionInstance",
            "getSoundVolumeOption",
            "m_231859_",
            "method_45578"
        };

        private static final String[] OPTION_MAP_FIELDS = new String[] {
            "soundSourceVolumes",
            "soundVolumeLevels",
            "f_231772_",
            "field_1874"
        };

        private static final String[] OPTION_GET_METHODS = new String[] {
            "get",
            "getValue",
            "m_231551_",
            "method_41753"
        };

        private static final String[] OPTION_SET_METHODS = new String[] {
            "set",
            "setValue",
            "m_231514_",
            "method_41748"
        };

        // Minecraft 1.7.10 – 1.18.2 & Cleanroom 1.12.2 float APIs
        private static final String[] SET_VOLUME_METHODS = new String[] {
            "setSoundSourceVolume",
            "setSoundLevel",
            "setSoundCategoryVolume",
            "func_186716_a",
            "func_151439_a",
            "m_92158_",
            "method_1632"
        };

        private static final String[] GET_VOLUME_METHODS = new String[] {
            "getSoundSourceVolume",
            "getSoundLevel",
            "getSoundCategoryVolume",
            "func_186711_a",
            "func_151438_a",
            "m_92147_",
            "method_1630"
        };

        // SoundManager runtime audio update methods
        private static final String[] SOUND_MANAGER_UPDATE_METHODS = new String[] {
            "updateSourceVolume",
            "updateCategoryVolume",
            "setSoundLevel",
            "m_120358_",
            "method_4865",
            "func_184399_a",
            "func_147684_a"
        };

        private static final String[] SCHEDULE_METHODS = new String[] {
            "execute",
            "addScheduledTask",
            "func_152344_a",
            "m_18707_",
            "method_18859"
        };

        private final Instrumentation instrumentation;
        private final String mcVersion;
        private final String loader;
        private final String profile;
        private final String variant;

        private Float originalMusicVolume;
        private boolean incompatible;
        private String activeAdapterKind = "uninitialized";
        private String lastStatus = "ready";

        MinecraftVolumeAdapter(
            Instrumentation instrumentation,
            String mcVersion,
            String loader,
            String profile,
            String variant) {
            this.instrumentation = instrumentation;
            this.mcVersion = mcVersion;
            this.loader = loader;
            this.profile = profile;
            this.variant = variant;
        }

        synchronized String getStatus() {
            return lastStatus;
        }

        synchronized String setMusicVolume(final float targetVolume, final boolean recordOriginal) {
            if (incompatible) {
                return "incompatible";
            }

            try {
                final Object client = locateClient();
                if (client == null) {
                    lastStatus = "waiting_for_client";
                    return lastStatus;
                }

                JpmsModuleOpener.ensureOpen(instrumentation, client.getClass(), EclAudioBridgeAgent.class);
                final Object options = locateOptions(client);
                final Object musicEnum = locateMusicCategory(client.getClass().getClassLoader());
                if (options == null || musicEnum == null) {
                    incompatible = true;
                    lastStatus = "incompatible";
                    return lastStatus;
                }

                JpmsModuleOpener.ensureOpen(instrumentation, options.getClass(), EclAudioBridgeAgent.class);
                JpmsModuleOpener.ensureOpen(instrumentation, musicEnum.getClass(), EclAudioBridgeAgent.class);

                boolean preferLegacy = shouldPreferLegacyFloatApi();
                boolean applied = preferLegacy
                    ? (tryApplyLegacyFloat(client, options, musicEnum, targetVolume, recordOriginal)
                        || tryApplyOptionInstance(client, options, musicEnum, targetVolume, recordOriginal))
                    : (tryApplyOptionInstance(client, options, musicEnum, targetVolume, recordOriginal)
                        || tryApplyLegacyFloat(client, options, musicEnum, targetVolume, recordOriginal));

                if (!applied) {
                    incompatible = true;
                    lastStatus = "incompatible";
                    return lastStatus;
                }

                lastStatus = "music_volume_" + String.format(Locale.ROOT, "%.1f", targetVolume)
                    + "|adapter=" + activeAdapterKind
                    + "|java=" + detectJavaMajor()
                    + "|jpms=" + JpmsModuleOpener.isJpmsSupported()
                    + "|variant=" + variant;
                return lastStatus;
            } catch (Throwable ignored) {
                incompatible = true;
                lastStatus = "incompatible";
                return lastStatus;
            }
        }

        synchronized String restoreOriginalVolume() {
            if (originalMusicVolume == null || incompatible) {
                lastStatus = "restored";
                return lastStatus;
            }

            float restore = originalMusicVolume;
            originalMusicVolume = null;
            return setMusicVolume(restore, false);
        }

        private boolean shouldPreferLegacyFloatApi() {
            if (profile.contains("legacy") || profile.contains("cleanroom")) {
                return true;
            }
            if (mcVersion.startsWith("1.7") || mcVersion.startsWith("1.8")
                || mcVersion.startsWith("1.9") || mcVersion.startsWith("1.10")
                || mcVersion.startsWith("1.11") || mcVersion.startsWith("1.12")
                || mcVersion.startsWith("1.13") || mcVersion.startsWith("1.14")
                || mcVersion.startsWith("1.15") || mcVersion.startsWith("1.16")
                || mcVersion.startsWith("1.17") || mcVersion.startsWith("1.18")) {
                return true;
            }
            return false;
        }

        private boolean tryApplyOptionInstance(
            final Object client,
            final Object options,
            final Object musicEnum,
            final float targetVolume,
            final boolean recordOriginal) {
            final Object optionInstance = locateSoundOptionInstance(options, musicEnum);
            if (optionInstance == null) {
                return false;
            }

            JpmsModuleOpener.ensureOpen(instrumentation, optionInstance.getClass(), EclAudioBridgeAgent.class);
            final Method getter = findMethod(optionInstance.getClass(), OPTION_GET_METHODS);
            final Method setter = findSingleArgMethod(optionInstance.getClass(), OPTION_SET_METHODS);
            if (setter == null) {
                return false;
            }

            if (recordOriginal && originalMusicVolume == null && getter != null) {
                try {
                    Object existing = getter.invoke(optionInstance);
                    if (existing instanceof Number) {
                        originalMusicVolume = ((Number) existing).floatValue();
                    }
                } catch (Throwable ignored) {
                }
            }

            final Object boxedValue = convertTargetValue(setter.getParameterTypes()[0], targetVolume);
            Runnable apply = new Runnable() {
                @Override
                public void run() {
                    try {
                        setter.invoke(optionInstance, boxedValue);
                        notifySoundManager(client, musicEnum, targetVolume);
                    } catch (Throwable ignored) {
                    }
                }
            };
            scheduleOnClientThread(client, apply);
            activeAdapterKind = "option_instance";
            return true;
        }

        private boolean tryApplyLegacyFloat(
            final Object client,
            final Object options,
            final Object musicEnum,
            final float targetVolume,
            final boolean recordOriginal) {
            final Method getter = findMethod(options.getClass(), GET_VOLUME_METHODS, musicEnum.getClass());
            final Method setter = findMethod(options.getClass(), SET_VOLUME_METHODS, musicEnum.getClass(), float.class);
            if (setter == null) {
                return false;
            }

            if (recordOriginal && originalMusicVolume == null && getter != null) {
                try {
                    Object existing = getter.invoke(options, musicEnum);
                    if (existing instanceof Number) {
                        originalMusicVolume = ((Number) existing).floatValue();
                    }
                } catch (Throwable ignored) {
                }
            }

            Runnable apply = new Runnable() {
                @Override
                public void run() {
                    try {
                        setter.invoke(options, musicEnum, targetVolume);
                        notifySoundManager(client, musicEnum, targetVolume);
                    } catch (Throwable ignored) {
                    }
                }
            };
            scheduleOnClientThread(client, apply);
            activeAdapterKind = "legacy_float";
            return true;
        }

        private Object locateSoundOptionInstance(Object options, Object musicEnum) {
            Method lookupMethod = findMethod(options.getClass(), OPTION_INSTANCE_METHODS, musicEnum.getClass());
            if (lookupMethod != null) {
                try {
                    Object value = lookupMethod.invoke(options, musicEnum);
                    if (value != null) {
                        return value;
                    }
                } catch (Throwable ignored) {
                }
            }

            Class<?> cls = options.getClass();
            for (String fieldName : OPTION_MAP_FIELDS) {
                Object mapObj = readFieldValue(cls, options, fieldName);
                if (mapObj instanceof Map) {
                    Object entry = ((Map<?, ?>) mapObj).get(musicEnum);
                    if (entry != null) {
                        return entry;
                    }
                }
            }
            return null;
        }

        private void notifySoundManager(Object client, Object musicEnum, float targetVolume) {
            Method getManager = findMethod(client.getClass(), SOUND_MANAGER_METHODS);
            if (getManager == null) {
                return;
            }
            try {
                Object manager = getManager.invoke(client);
                if (manager == null) {
                    return;
                }
                JpmsModuleOpener.ensureOpen(instrumentation, manager.getClass(), EclAudioBridgeAgent.class);
                Method update = findMethod(manager.getClass(), SOUND_MANAGER_UPDATE_METHODS, musicEnum.getClass(), float.class);
                if (update != null) {
                    update.invoke(manager, musicEnum, targetVolume);
                }
            } catch (Throwable ignored) {
            }
        }

        private Object locateClient() {
            String[] classOrder = "fabric".equals(loader)
                ? FABRIC_FIRST_CLIENT_CLASSES
                : MOJANG_FIRST_CLIENT_CLASSES;

            // 1. Search all loaded classes via Instrumentation (handles KnotClassLoader,
            //    ModuleClassLoader, TransformingClassLoader, LaunchClassLoader, Cleanroom).
            List<Class<?>> candidateClasses = new ArrayList<Class<?>>();
            if (instrumentation != null) {
                try {
                    Class<?>[] loaded = instrumentation.getAllLoadedClasses();
                    for (String expectedName : classOrder) {
                        for (Class<?> cls : loaded) {
                            if (expectedName.equals(cls.getName())) {
                                candidateClasses.add(cls);
                            }
                        }
                    }
                } catch (Throwable ignored) {
                }
            }

            // 2. Fallback to context & system classloaders.
            ClassLoader ctxLoader = Thread.currentThread().getContextClassLoader();
            ClassLoader sysLoader = ClassLoader.getSystemClassLoader();
            for (String className : classOrder) {
                tryAddClass(candidateClasses, className, ctxLoader);
                if (sysLoader != ctxLoader) {
                    tryAddClass(candidateClasses, className, sysLoader);
                }
            }

            for (Class<?> cls : candidateClasses) {
                JpmsModuleOpener.ensureOpen(instrumentation, cls, EclAudioBridgeAgent.class);
                for (String methodName : INSTANCE_METHODS) {
                    try {
                        Method method = cls.getMethod(methodName);
                        method.setAccessible(true);
                        Object instance = method.invoke(null);
                        if (instance != null) {
                            return instance;
                        }
                    } catch (Throwable ignored) {
                    }
                }
            }
            return null;
        }

        private static void tryAddClass(List<Class<?>> list, String className, ClassLoader loader) {
            if (loader == null) {
                return;
            }
            try {
                Class<?> cls = Class.forName(className, false, loader);
                if (!list.contains(cls)) {
                    list.add(cls);
                }
            } catch (Throwable ignored) {
            }
        }

        private static Object locateOptions(Object client) {
            Class<?> cls = client.getClass();
            for (String fieldName : OPTIONS_FIELDS) {
                Object value = readFieldValue(cls, client, fieldName);
                if (value != null) {
                    return value;
                }
            }
            return null;
        }

        private static Object readFieldValue(Class<?> cls, Object target, String fieldName) {
            Class<?> current = cls;
            while (current != null && current != Object.class) {
                try {
                    Field field = current.getDeclaredField(fieldName);
                    field.setAccessible(true);
                    Object value = field.get(target);
                    if (value != null) {
                        return value;
                    }
                } catch (Throwable ignored) {
                }
                current = current.getSuperclass();
            }
            return null;
        }

        private Object locateMusicCategory(ClassLoader clientLoader) {
            List<Class<?>> enumCandidates = new ArrayList<Class<?>>();
            if (clientLoader != null) {
                for (String enumName : CATEGORY_ENUMS) {
                    tryAddClass(enumCandidates, enumName, clientLoader);
                }
            }
            if (instrumentation != null) {
                try {
                    Class<?>[] loaded = instrumentation.getAllLoadedClasses();
                    for (String enumName : CATEGORY_ENUMS) {
                        for (Class<?> cls : loaded) {
                            if (enumName.equals(cls.getName()) && !enumCandidates.contains(cls)) {
                                enumCandidates.add(cls);
                            }
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
            for (String enumName : CATEGORY_ENUMS) {
                tryAddClass(enumCandidates, enumName, ClassLoader.getSystemClassLoader());
            }

            for (Class<?> enumClass : enumCandidates) {
                try {
                    Object[] constants = enumClass.getEnumConstants();
                    if (constants == null) {
                        continue;
                    }
                    for (Object constant : constants) {
                        if ("MUSIC".equalsIgnoreCase(constant.toString())) {
                            return constant;
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
            return null;
        }

        private static Method findMethod(Class<?> type, String[] candidates, Class<?>... params) {
            for (String name : candidates) {
                try {
                    Method method = type.getMethod(name, params);
                    method.setAccessible(true);
                    return method;
                } catch (NoSuchMethodException ignored) {
                }
                try {
                    Method method = type.getDeclaredMethod(name, params);
                    method.setAccessible(true);
                    return method;
                } catch (NoSuchMethodException ignored) {
                }
            }
            return null;
        }

        private static Method findSingleArgMethod(Class<?> type, String[] candidates) {
            for (String name : candidates) {
                for (Method method : type.getMethods()) {
                    if (name.equals(method.getName()) && method.getParameterTypes().length == 1) {
                        method.setAccessible(true);
                        return method;
                    }
                }
            }
            return null;
        }

        private static Object convertTargetValue(Class<?> paramType, float targetVolume) {
            if (paramType == float.class || paramType == Float.class) {
                return Float.valueOf(targetVolume);
            }
            return Double.valueOf((double) targetVolume);
        }

        private static void scheduleOnClientThread(Object client, Runnable task) {
            Method scheduler = findMethod(client.getClass(), SCHEDULE_METHODS, Runnable.class);
            if (scheduler != null) {
                try {
                    scheduler.invoke(client, task);
                    return;
                } catch (Throwable ignored) {
                }
            }
            task.run();
        }

        private static String detectJavaMajor() {
            String spec = System.getProperty("java.specification.version", "8");
            if (spec.startsWith("1.")) {
                return spec.substring(2);
            }
            return spec;
        }
    }
}
