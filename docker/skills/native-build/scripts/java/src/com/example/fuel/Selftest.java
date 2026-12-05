package com.example.fuel;

/** Loads the library and calls it, so a broken link fails here and not in the customer's application. */
public final class Selftest {

    public static void main(String[] args) {
        int result = new Fuel().add(2, 3);

        if (result != 5) {
            System.err.println("SELFTEST FAILED: add(2,3) returned " + result);
            System.exit(1);
        }

        System.out.println("SELFTEST OK: add(2,3) = " + result);
    }
}
