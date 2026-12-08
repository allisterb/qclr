/*
 * QClr.Rt's arm64 helpers (QCLR task 0017), in assembly because the JIT calls them with a fixed register contract.
 * With no GC, a write barrier is only the store, a store-release as the memory model requires for publishing a
 * reference. The arm64 JIT probes the stack inline, so there is no stack-probe helper.
 */
    .text

/* RhpAssignRefArm64 / RhpCheckedAssignRefArm64: x14 = destination, x15 = reference; x14 advances by 8. */
    .globl RhpAssignRefArm64
    .type RhpAssignRefArm64, %function
RhpAssignRefArm64:
    stlr    x15, [x14]
    add     x14, x14, #8
    ret
    .size RhpAssignRefArm64, . - RhpAssignRefArm64

    .globl RhpCheckedAssignRefArm64
    .type RhpCheckedAssignRefArm64, %function
RhpCheckedAssignRefArm64:
    stlr    x15, [x14]
    add     x14, x14, #8
    ret
    .size RhpCheckedAssignRefArm64, . - RhpCheckedAssignRefArm64

/* RhpByRefAssignRefArm64: copy the reference at [x13] to [x14]; both advance by 8 (x15 is scratch). */
    .globl RhpByRefAssignRefArm64
    .type RhpByRefAssignRefArm64, %function
RhpByRefAssignRefArm64:
    ldr     x15, [x13], #8
    stlr    x15, [x14]
    add     x14, x14, #8
    ret
    .size RhpByRefAssignRefArm64, . - RhpByRefAssignRefArm64

    .section .note.GNU-stack, "", %progbits
