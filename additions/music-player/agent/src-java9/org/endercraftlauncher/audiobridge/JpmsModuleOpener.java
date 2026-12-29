// SPDX-License-Identifier: GPL-3.0-only
package org.endercraftlauncher.audiobridge;

import java.lang.instrument.Instrumentation;
import java.util.Collections;
import java.util.HashMap;
import java.util.Map;
import java.util.Set;

/**
 * Java 9+ JPMS-aware module opener (compiled for Java 17 / 21 / 25 and MR-JAR META-INF/versions/17).
 * Allows reflective access to Minecraft client classes loaded inside named modules
 * (for example Forge ModLauncher / NeoForge SecureJarHandler / Java 17-25 strong encapsulation).
 */
final class JpmsModuleOpener {
    private JpmsModuleOpener() {
    }

    static void ensureOpen(Instrumentation instrumentation, Class<?> targetClass, Class<?> agentClass) {
        if (instrumentation == null || targetClass == null || agentClass == null) {
            return;
        }
        try {
            Module targetModule = targetClass.getModule();
            Module agentModule = agentClass.getModule();
            if (targetModule == null || !targetModule.isNamed() || targetModule == agentModule) {
                return;
            }
            if (!instrumentation.isModifiableModule(targetModule)) {
                return;
            }

            Package pkg = targetClass.getPackage();
            if (pkg == null) {
                return;
            }
            String packageName = pkg.getName();
            if (packageName == null || packageName.isEmpty()) {
                return;
            }

            Set<Module> readers = Collections.singleton(agentModule);
            Map<String, Set<Module>> extraExports = new HashMap<>();
            extraExports.put(packageName, readers);
            Map<String, Set<Module>> extraOpens = new HashMap<>();
            extraOpens.put(packageName, readers);

            instrumentation.redefineModule(
                targetModule,
                Collections.emptySet(),
                extraExports,
                extraOpens,
                Collections.emptySet(),
                Collections.emptyMap());
        } catch (Throwable ignored) {
            // Fault isolation (ADR 0067 §7): never interfere with Minecraft startup or runtime.
        }
    }

    static boolean isJpmsSupported() {
        return true;
    }
}
