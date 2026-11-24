import Foundation

/// The last sync response that carried a Remote Config snapshot, kept on disk so a start
/// without network resolves the same values and experiments as the previous run.
enum ConfigCache {
    static func load(from path: String) -> String? {
        try? String(contentsOfFile: path, encoding: .utf8)
    }

    static func save(_ response: String, to path: String) {
        let url = URL(fileURLWithPath: path)
        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(response.utf8).write(to: url, options: .atomic)
        } catch {
            // The snapshot stays applied in memory; the next one the server sends is saved again.
        }
    }
}
