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
import java.util.HashMap;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * ECL Minecraft Audio Bridge Java Agent (ADR 0067).
 *
 * <p>Runs inside the explicitly selected Minecraft JVM when authorized by the user.
 * Connects only to the loopback ECL Core control port with a per-session random token and
 * executes only minimal MUSIC category volume commands (0.0 / 1.0 / RESTORE).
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

        final MinecraftVolumeAdapter adapter = new MinecraftVolumeAdapter();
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
                    String status = adapter.setMusicVolume(volume);
                    sendStatus(writer, status);
                } else {
                    sendStatus(writer, "unknown_command");
                }
            }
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
     * Cross-version reflection adapter targeting only the Minecraft MUSIC sound category.
     * Supports modern Mojang/Official/Fabric/NeoForge/Forge and legacy 1.7.10/1.12.2 naming candidates,
     * plus a test double hook class when verified under a standalone JVM harness.
     */
    static final class MinecraftVolumeAdapter {
        private static final String[] CLIENT_CLASSES = new String[] {
            "net.minecraft.client.Minecraft",
            "net.minecraft.class_310",
            "org.endercraftlauncher.audiobridge.TestMinecraftClient"
        };

        private static final String[] INSTANCE_METHODS = new String[] {
            "getInstance",
            "getMinecraft",
            "func_71410_x",
            "method_1551"
        };

        private static final String[] OPTIONS_FIELDS = new String[] {
            "options",
            "gameSettings",
            "field_71474_y",
            "field_1690"
        };

        private static final String[] CATEGORY_ENUMS = new String[] {
            "net.minecraft.sounds.SoundSource",
            "net.minecraft.util.SoundCategory",
            "net.minecraft.client.audio.SoundCategory",
            "net.minecraft.class_3419",
            "org.endercraftlauncher.audiobridge.TestSoundCategory"
        };

        private static final String[] SET_VOLUME_METHODS = new String[] {
            "setSoundSourceVolume",
            "setSoundLevel",
            "setSoundCategoryVolume",
            "func_186716_a",
            "func_151439_a",
            "method_1632"
        };

        private static final String[] GET_VOLUME_METHODS = new String[] {
            "getSoundSourceVolume",
            "getSoundLevel",
            "getSoundCategoryVolume",
            "func_186711_a",
            "func_151438_a",
            "method_1630"
        };

        private static final String[] SCHEDULE_METHODS = new String[] {
            "execute",
            "addScheduledTask",
            "func_152344_a",
            "method_18859"
        };

        private Float originalMusicVolume;
        private boolean incompatible;
        private String lastStatus = "ready";

        synchronized String getStatus() {
            return lastStatus;
        }

        synchronized String setMusicVolume(final float targetVolume) {
            if (incompatible) {
                return "incompatible";
            }

            try {
                final Object client = locateClient();
                if (client == null) {
                    lastStatus = "waiting_for_client";
                    return lastStatus;
                }

                final Object options = locateOptions(client);
                final Object musicEnum = locateMusicCategory(client.getClass().getClassLoader());
                if (options == null || musicEnum == null) {
                    incompatible = true;
                    lastStatus = "incompatible";
                    return lastStatus;
                }

                final Method getter = findMethod(options.getClass(), GET_VOLUME_METHODS, musicEnum.getClass());
                final Method setter = findMethod(options.getClass(), SET_VOLUME_METHODS, musicEnum.getClass(), float.class);
                if (setter == null) {
                    incompatible = true;
                    lastStatus = "incompatible";
                    return lastStatus;
                }

                if (originalMusicVolume == null && getter != null) {
                    Object existing = getter.invoke(options, musicEnum);
                    if (existing instanceof Number) {
                        originalMusicVolume = ((Number) existing).floatValue();
                    }
                }

                Runnable apply = new Runnable() {
                    @Override
                    public void run() {
                        try {
                            setter.invoke(options, musicEnum, targetVolume);
                        } catch (Throwable ignored) {
                        }
                    }
                };
                scheduleOnClientThread(client, apply);
                lastStatus = "music_volume_" + String.format(Locale.ROOT, "%.1f", targetVolume);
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
            return setMusicVolume(restore);
        }

        private static Object locateClient() {
            ClassLoader loader = Thread.currentThread().getContextClassLoader();
            if (loader == null) {
                loader = ClassLoader.getSystemClassLoader();
            }
            for (String className : CLIENT_CLASSES) {
                try {
                    Class<?> cls = Class.forName(className, false, loader);
                    for (String methodName : INSTANCE_METHODS) {
                        try {
                            Method method = cls.getMethod(methodName);
                            Object instance = method.invoke(null);
                            if (instance != null) {
                                return instance;
                            }
                        } catch (NoSuchMethodException ignored) {
                        }
                    }
                } catch (Throwable ignored) {
                }
            }
            return null;
        }

        private static Object locateOptions(Object client) {
            Class<?> cls = client.getClass();
            for (String fieldName : OPTIONS_FIELDS) {
                try {
                    Field field = cls.getField(fieldName);
                    Object value = field.get(client);
                    if (value != null) {
                        return value;
                    }
                } catch (Throwable ignored) {
                }
                try {
                    Field field = cls.getDeclaredField(fieldName);
                    field.setAccessible(true);
                    Object value = field.get(client);
                    if (value != null) {
                        return value;
                    }
                } catch (Throwable ignored) {
                }
            }
            return null;
        }

        private static Object locateMusicCategory(ClassLoader loader) {
            if (loader == null) {
                loader = ClassLoader.getSystemClassLoader();
            }
            for (String enumName : CATEGORY_ENUMS) {
                try {
                    Class<?> enumClass = Class.forName(enumName, false, loader);
                    Object[] constants = enumClass.getEnumConstants();
                    if (constants == null) {
                        continue;
                    }
                    for (Object constant : constants) {
                        String name = constant.toString();
                        if ("MUSIC".equalsIgnoreCase(name)) {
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
            }
            return null;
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
    }
}
