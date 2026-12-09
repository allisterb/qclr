# QCLR
A complete .NET runtime and development environment for QNX designed for memory-safe realtime applications.
## About
QCLR is a complete .NET runtime and development environment for QNX 8.0 designed for memory-safe realtime applications. QCLR's goal is to bring all the advantages of automatic memory management and static typing and portability and access to one of the world's top enterprise development ecosystems to QNX, while retaining the reliability and latency-sensitivity and determinism necessary for realtime applications.

The QCLR runtimes provide multiple tiers of .NET support with different garbage collection and latency and compatibility characteristics suitable for different realtime requirements, while providing access to native QNX features like priority setting and message passing and libraries like the QNX Sensor Framework. QCLR Tier 0 compiles C# code to native aarch64 or x86_64 code without a managed runtime and garbage collector and with binding to QNX's native libraries. QCLR Tier 2 supports code and NuGet packages that target the full .NET 10 framework on QNX. This allows .NET developers to write and port code that takes optimal advantage of QNX's unique architecture and features, and supports hybrid architectures for embedded solutions where standard priority .NET processes can run tasks like computer vision or voice recognition or data management, and communicate with higher-priority realtime processes written in C# or C++. Development teams can reuse their existing .NET knowledge and skills and code and reduce the time and engineering effort required for developing realtime QNX applications. 

The QCLR development tools allow developers to easily target QNX from their existing IDEs like Visual Studio and Visual Studio Code and JetBrains Rider, while re-using their existing .NET IDE knowledge and projects and code and package dependencies. Developers work with standard .csproj projects with all available IDE features and conveniences and can build for QNX targets and deploy over a network right from their IDE without installing any custom extensions or tools. The dedicated QCLR extensions also allow developers to debug .NET applications on a QNX device from Visual Studio on Windows or Visual Studio Code on its supported platforms.

Using QCLR teams can:

* **Rely on a high-level language that also supports performance-intensive and realtime tasks** Unlike Python, QCLR C# code is statically-typed and supports high-performance features like multithreading, async execution, and JIT compilation using its standard runtime, as well as a specially tuned lightweight runtime and garbage collector for better latency sensitivity, and AOT compilation to native code without a managed runtime for realtime application requirements.
(Rewrite, from: https://www.aicas.com/products/jamaicavm/#)
* **Reuse existing .NET skills and knowledge for QNX embedded development**. Build QNX apps on one of the world's top ecosystem of developers, libraries, tools, and APIs instead of creating a separate embedded software team. Reduce training and hiring effort while increasing the value of existing software assets across the product lifecycle.
* **Reduce software defects and engineering effort** Use a statically-typed, memory-safe language to eliminate large classes of manual memory-management and dynamic typing errors. Spend less engineering time on type mismatches, memory management and corruption, and related debugging and reduce the cost and risk of software defects.
* **Cut embedded development time** Reuse .NET skills, applications, libraries, and standardized APIs instead of building and maintaining separate software stacks. Reduce development efforts, shorten time-to-market, and make existing engineering expertise immediately productive on QNX targets.
## Inspiration

## How we built it

QCLR provides two mah=jor categories of toold:

## .NET Runtimes
.NET support in QCLR is ddivided into tiers each represented by a framework moniker in a .NET project's MSBuild project file:

### Tier 0
Framework moniker: `netrt10`
`netrt10` is designed for realtime deterministic QNX processes. C# code is compiled to native `aarhch64` or `x86_64` code by Microsoft's [ILCompiler](https://www.nuget.org/packages/Microsoft.DotNet.ILCompiler/10.0.15#readme-body-tab) Only a minimal runtime is provided for `netrt10` applications consisting of C# language support and bindings to QNX native libraries for operations like message passing and access to libraris 

### Tier 1
Framework moniker: `netnano1.0`
`netnano1.0` is a port of the [nanoCLR .NET runtime](https://github.com/nanoframework/nf-interpreter) together with an incremental garbage collector based on the Perc and JamaicaVM 
