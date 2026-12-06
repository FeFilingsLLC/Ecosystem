#include "fuel.h"

#include <string>

namespace fuel {

// Real C++ behind the C facade, so the build proves it compiles as C++ (templates, the standard library) and
// not merely as C with a .cpp extension.
//
// ⚠️ THE STRING IS DELIBERATE. Without it this file compiles to a handful of integer instructions that need
// nothing from libc, the linked .so has no NEEDED entry and no GLIBC_ symbol versions, and every ABI check in
// build/verify.sh passes by having nothing to check. A sample that cannot fail is not a test.
class Adder {
public:
    explicit Adder(int base) : _base(base) {}

    int add(int a, int b) const { return _base + a + b; }

    std::string describe(int value) const { return std::to_string(value); }

private:
    int _base;
};

} // namespace fuel

extern "C" int fuel_add(int a, int b)
{
    fuel::Adder adder(0);

    int sum = adder.add(a, b);

    // std::to_string allocates through the standard library's operator new, which reaches libc — that is what
    // puts a real glibc requirement on the artifact.
    std::string rendered = adder.describe(sum);

    return rendered.empty() ? -1 : sum;
}
