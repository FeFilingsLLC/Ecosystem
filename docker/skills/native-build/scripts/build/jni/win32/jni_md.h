/*
 * jni_md.h for Windows (x64), vendored.
 *
 * ⚠️ WHY THIS FILE IS IN THE REPOSITORY. A JDK installed on Linux ships ONLY its own platform's
 * machine-dependent header (`include/linux/jni_md.h`); `jni.h` includes <jni_md.h> unconditionally, so a
 * cross-build for Windows cannot compile without the Windows one. It is not in the JDK tarball because no
 * Linux JDK needs it.
 *
 * It is OpenJDK's interface header (GPLv2 with the Classpath Exception), unmodified in meaning: JNIEXPORT/
 * JNIIMPORT are the DLL import/export decorations and JNICALL is the calling convention. Vendoring an
 * interface header like this is the normal way to cross-compile JNI; it carries no implementation.
 *
 * ⚠️ THE TYPES MATTER AND ARE NOT PORTABLE. On Windows (LLP64) `long` is 32 bits, so `jint` is a long here
 * while it is an int on Linux. That is exactly Java's 32-bit int in both cases — do not "fix" it.
 */
#ifndef _JAVASOFT_JNI_MD_H_
#define _JAVASOFT_JNI_MD_H_

#ifndef JNIEXPORT
#define JNIEXPORT __declspec(dllexport)
#endif

#ifndef JNIIMPORT
#define JNIIMPORT __declspec(dllimport)
#endif

#ifndef JNICALL
#define JNICALL __stdcall
#endif

typedef long jint;
typedef __int64 jlong;
typedef signed char jbyte;

#endif /* !_JAVASOFT_JNI_MD_H_ */
