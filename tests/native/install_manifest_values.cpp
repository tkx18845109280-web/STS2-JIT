#include "JitGatePolicy.h"
#include <cassert>
#include <cstring>
#include <string>
#include <cstdio>

int main() {
    std::string digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    assert(STS2ValidSha256(digest.data(), digest.size()));
    assert(STS2ValidSha256("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", 64));
    assert(!STS2ValidSha256(nullptr, 64));
    assert(!STS2ValidSha256(digest.data(), 63));
    assert(!STS2ValidSha256(digest.data(), 65));
    for (size_t index = 0; index < digest.size(); ++index) {
        std::string invalid = digest;
        invalid[index] = 'g';
        assert(!STS2ValidSha256(invalid.data(), invalid.size()));
        invalid[index] = '\0';
        assert(!STS2ValidSha256(invalid.data(), invalid.size()));
    }
    for (const char *name : {"sts2.dll", "0Harmony.dll", "System.Private.CoreLib.dll", "game.DLL"})
        assert(STS2ValidManagedName(name, std::strlen(name)));
    for (const char *name : {"", "../sts2.dll", "sub/game.dll", "/game.dll", "sub\\game.dll",
                            "C:game.dll", ".dll", ".hidden.dll", " game.dll", "game.dll ", "game.exe", "game\n.dll"})
        assert(!STS2ValidManagedName(name, std::strlen(name)));
    std::string embeddedNul("game\0.dll", 9);
    assert(!STS2ValidManagedName(embeddedNul.data(), embeddedNul.size()));
    assert(!STS2ValidManagedName(nullptr, 8));
    std::string longest(176, 'a');
    longest += ".dll";
    assert(STS2ValidManagedName(longest.data(), longest.size()));
    longest.insert(0, "a");
    assert(!STS2ValidManagedName(longest.data(), longest.size()));

    uint64_t parsed = 0;
    assert(STS2PositiveDecimal("1", 1, &parsed) && parsed == 1);
    assert(STS2PositiveDecimal("18446744073709551615", 20, &parsed) && parsed == UINT64_MAX);
    for (const char *value : {"", "0", "-1", "+1", "1.5", "1e3", " 1", "1 ", "true",
                             "18446744073709551616", "999999999999999999999"})
        assert(!STS2PositiveDecimal(value, std::strlen(value), &parsed));
    assert(!STS2PositiveDecimal(nullptr, 1, &parsed));
    assert(!STS2PositiveDecimal("1", 1, nullptr));
    std::puts("Install manifest value checks passed (hashes, safe DLL names and unsigned integer overflow)");
}
