// swift-tools-version: 5.10
import PackageDescription

let package = Package(
    name: "Vault",
    platforms: [.macOS(.v14)],
    products: [
        .library(name: "VaultCore", targets: ["VaultCore"]),
        .library(name: "VaultTransport", targets: ["VaultTransport"]),
        .executable(name: "VaultApp", targets: ["VaultApp"]),
        .executable(name: "VaultBrowserBridge", targets: ["VaultBrowserBridge"]),
    ],
    targets: [
        .target(name: "VaultTransport", linkerSettings: [.linkedLibrary("curl")]),
        .target(name: "VaultCore", dependencies: ["VaultTransport"]),
        .executableTarget(name: "VaultApp", dependencies: ["VaultCore"]),
        .executableTarget(name: "VaultBrowserBridge", dependencies: ["VaultCore"]),
        .testTarget(name: "VaultCoreTests", dependencies: ["VaultCore"], resources: [.copy("Fixtures")]),
        .testTarget(name: "VaultAppTests", dependencies: ["VaultApp", "VaultCore"]),
    ]
)
