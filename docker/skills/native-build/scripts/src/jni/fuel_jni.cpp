// The JNI facade. ⚠️ It includes the header javac -h generated, so a Java signature the C++ does not match is
// a compile error here rather than an UnsatisfiedLinkError at the customer.
#include "com_example_fuel_Fuel.h"

#include "fuel.h"

extern "C" JNIEXPORT jint JNICALL Java_com_example_fuel_Fuel_add(JNIEnv*, jobject, jint a, jint b)
{
    return fuel_add(a, b);
}
