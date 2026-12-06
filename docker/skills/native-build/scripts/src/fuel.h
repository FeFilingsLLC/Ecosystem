#pragma once

// The C surface. ⚠️ Nothing C++ may appear in a JNI signature: the Windows DLL is cross-compiled with mingw,
// whose C++ ABI is not MSVC's. A C ABI is interchangeable, a class layout is not.
extern "C" int fuel_add(int a, int b);
