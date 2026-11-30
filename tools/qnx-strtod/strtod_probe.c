/* Probe for nanoCLR's NanoClr_StrToDouble (ext/nf-interpreter/src/CLR/Include/nanoCLR_StrToDouble.h), built and run
   by tools/nf_strtod_test.py. For each line of the corpus file argv[1], with the stack below the call pre-filled with
   0xAA (QNX libc strtod reads stale stack): "<line no> <bits> <end> <libc strtod bits> <libc strtod end>", bits in
   hex, ends as offsets. With QCLR_BAD_GUESS defined, the first guess is deliberately wrong (0, +inf, or 10^10,
   10^-10 or about 4500 ulps off), so decimal parses take the stepping loop and, when it does not converge,
   bisection. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef QCLR_BAD_GUESS
static unsigned long guesses;

static double BadGuess(const char *s, char **end)
{
    double d = (double)strtold(s, end);
    switch (guesses++ % 5)
    {
    case 0:
        return 0.0;
    case 1:
        return d * 1e10;
    case 2:
        return d * 1e-10;
    case 3:
        return 1e308 * 10;
    default:
        return d * (1 + 1e-12);
    }
}
#define NANOCLR_STRTOD_GUESS(s, end) BadGuess((s), (end))
#endif

#include "nanoCLR_StrToDouble.h"

static __attribute__((noinline)) void Dirty(unsigned char pattern)
{
    volatile unsigned char buf[16384];
    memset((void *)buf, pattern, sizeof buf);
    __asm__ volatile("" : : "r"(buf) : "memory");
}

int main(int argc, char **argv)
{
    static char line[16384];
    FILE *f = argc > 1 ? fopen(argv[1], "r") : NULL;
    if (!f)
    {
        fprintf(stderr, "usage: strtod_probe CORPUS\n");
        return 2;
    }
    for (long n = 1; fgets(line, sizeof line, f); n++)
    {
        char *ours, *libc;
        unsigned long long a, b;
        line[strcspn(line, "\r\n")] = 0;
        Dirty(0xAA);
        double d = NanoClr_StrToDouble(line, &ours);
        Dirty(0xAA);
        double e = strtod(line, &libc);
        memcpy(&a, &d, sizeof a);
        memcpy(&b, &e, sizeof b);
        printf("%ld %016llX %ld %016llX %ld\n", n, a, (long)(ours - line), b, (long)(libc - line));
    }
    return 0;
}
