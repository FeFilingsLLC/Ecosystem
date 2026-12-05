package com.example.fuel;

/**
 * The Java face of the library. The natives are shipped BESIDE the jar and installed by the application
 * (jniLibs on Android, natives/<target>/ on the desktop), so this class only asks for the library by name.
 */
public final class Fuel {

    static {
        System.loadLibrary("fuel");
    }

    public native int add(int a, int b);
}
