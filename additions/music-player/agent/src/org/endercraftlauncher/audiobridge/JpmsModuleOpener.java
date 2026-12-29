// SPDX-License-Identifier: GPL-3.0-only
package org.endercraftlauncher.audiobridge;

import java.lang.instrument.Instrumentation;

/**
 * Java 8 baseline no-op module opener.
 * On Java 9+ (compiled for JDK 17 / JDK 21 / JDK 25 and Multi-Release META-INF/versions/17),
 * this class is replaced by the JPMS-aware implementation using Instrumentation.redefineModule.
 */
final class JpmsModuleOpener {
    private JpmsModuleOpener() {
    }

    static void ensureOpen(Instrumentation instrumentation, Class<?> targetClass, Class<?> agentClass) {
        // Java 8 has no JPMS module boundaries.
    }

    static boolean isJpmsSupported() {
        return false;
    }
}
