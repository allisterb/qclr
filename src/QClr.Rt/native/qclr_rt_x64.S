/*
 * QClr.Rt's x86_64 helpers (QCLR task 0017), in assembly because the JIT calls them with a fixed register contract.
 * With no GC, a write barrier is only the store; the stack probe touches each page of a large frame in order.
 *
 * SAFETY MODULE: the x86_64 helpers ILCompiler's code calls with a fixed register contract (write barriers, the stack
 * probe).
 * Preconditions: the JIT passes a valid destination and reference (its own register contract); the probe is called
 * with a frame size the JIT computed.
 * Tests: tools/qclr_tier0_test.py:eager_cctor_reference (the write barrier; no test has a frame big enough, over 4 KiB,
 * to call the stack probe)
 * Mitigations: a probe past the guard page faults into the native layer's handler, which fails fast (ReasonMemoryFault),
 * on its own signal stack on the main thread.
 */
    .intel_syntax noprefix
    .text

/* RhpAssignRef / RhpCheckedAssignRef: rdi = destination, rsi = object reference. */
    .globl RhpAssignRef
    .type RhpAssignRef, @function
RhpAssignRef:
    mov     [rdi], rsi
    ret
    .size RhpAssignRef, . - RhpAssignRef

    .globl RhpCheckedAssignRef
    .type RhpCheckedAssignRef, @function
RhpCheckedAssignRef:
    mov     [rdi], rsi
    ret
    .size RhpCheckedAssignRef, . - RhpCheckedAssignRef

/* RhpByRefAssignRef: copy the reference at [rsi] to [rdi], then advance both by 8 (rcx is scratch). */
    .globl RhpByRefAssignRef
    .type RhpByRefAssignRef, @function
RhpByRefAssignRef:
    mov     rcx, [rsi]
    mov     [rdi], rcx
    add     rdi, 8
    add     rsi, 8
    ret
    .size RhpByRefAssignRef, . - RhpByRefAssignRef

/*
 * RhpStackProbe: r11 = the lowest address of the frame being allocated; rsp is somewhere on the last probed page.
 * Touches every page from below rsp down to r11, in order, so a stack overflow hits the guard page. r11 is preserved.
 * The contract and the probe loop follow dotnet/runtime's src/coreclr/nativeaot/Runtime/amd64/MiscStubs.S
 * (Copyright .NET Foundation, MIT).
 */
    .globl RhpStackProbe
    .type RhpStackProbe, @function
RhpStackProbe:
    push    rbp
    mov     rbp, rsp
    and     rsp, -0x1000
1:
    sub     rsp, 0x1000
    test    dword ptr [rsp], eax
    cmp     rsp, r11
    jg      1b
    mov     rsp, rbp
    pop     rbp
    ret
    .size RhpStackProbe, . - RhpStackProbe

    .section .note.GNU-stack, "", @progbits
