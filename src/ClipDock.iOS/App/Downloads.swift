import AVFoundation
import Foundation
import Observation
import UIKit

private enum SaveError: LocalizedError {
    case single, format, download, storage, engine, live, offline, login, missing, region, protectedMedia, page, refused

    var errorDescription: String? {
        switch self {
        case .single: return String(localized: "Choose one public video or audio link at a time.")
        case .format: return String(localized: "This media format can’t be saved on iPhone.")
        case .download: return String(localized: "Couldn’t download the file. Check your connection and make sure the link opens without signing in.")
        case .storage: return String(localized: "Couldn’t save the file. Check the available space on your iPhone.")
        case .engine: return String(localized: "Couldn’t start the downloader. Reinstall ClipDock and try again.")
        case .live: return String(localized: "Live streams can’t be saved until they end. Try again after the stream is over.")
        case .offline: return String(localized: "The channel isn’t live right now. To save a past stream, copy the link of that video.")
        case .login: return String(localized: "This video requires signing in. Only videos that open without signing in can be saved.")
        case .missing: return String(localized: "The video wasn’t found. Check that it hasn’t been deleted or made private.")
        case .region: return String(localized: "This video isn’t available in your region.")
        case .protectedMedia: return String(localized: "Copy-protected (DRM) videos can’t be saved.")
        case .page: return String(localized: "No video was found on this page. Copy the link of the video itself.")
        case .refused: return String(localized: "The site refused the request. Try again later.")
        }
    }
}

private struct MediaResult: Decodable {
    let title: String?
    let files: [String]?
    let remux: Bool?
    let lengths: [Double]?
    let error: String?
}

/// The link in what was copied: apps often share it inside a sentence, together with the title.
private func linkText(in text: String) -> String? {
    let whole = text.trimmingCharacters(in: .whitespacesAndNewlines)
    let options: String.CompareOptions = [.regularExpression, .caseInsensitive]
    if whole.range(of: "^https?://\\S+$", options: options) != nil { return whole }
    guard let place = whole.range(of: "(?<!blob:)https?://[^\\s<>\"“”「」『』（）【】、。，！？]+", options: options) else { return nil }
    var link = whole[place]
    while let last = link.last, ".,;:!?*'".contains(last) ||
            (last == ")" && link.filter({ $0 == ")" }).count > link.filter({ $0 == "(" }).count) {
        link.removeLast()
    }
    return String(link)
}

private func fetchMedia(_ link: URL, into folder: URL, task: Task<Void, Never>,
                        onProgress: @escaping @MainActor @Sendable (Int) -> Void) async throws -> MediaResult {
    let json: String? = await withCheckedContinuation { continuation in
        DispatchQueue.global(qos: .userInitiated).async {
            var previous = -2
            let result = CDDownload(link.absoluteString, folder.path) { value in
                guard !task.isCancelled else { return false }
                if value != previous {
                    DispatchQueue.main.async {
                        if !task.isCancelled { onProgress(value) }
                    }
                    previous = value
                }
                return true
            }
            // Deliver all queued progress updates before switching to file verification.
            DispatchQueue.main.async { continuation.resume(returning: result) }
        }
    }
    try Task.checkCancellation()
    guard let json, let media = try? JSONDecoder().decode(MediaResult.self, from: Data(json.utf8)) else {
        throw SaveError.engine
    }
    switch media.error {
    case nil: return media
    case "single": throw SaveError.single
    case "format": throw SaveError.format
    case "live": throw SaveError.live
    case "offline": throw SaveError.offline
    case "login": throw SaveError.login
    case "missing": throw SaveError.missing
    case "region": throw SaveError.region
    case "protected": throw SaveError.protectedMedia
    case "page": throw SaveError.page
    case "refused": throw SaveError.refused
    default: throw SaveError.download
    }
}

@concurrent
private func finishedMedia(_ files: [URL], in folder: URL, remux: Bool, duration: Double) async throws -> URL {
    guard let first = files.first, files.count <= 2 else { throw SaveError.format }
    var output = first
    if remux || files.count == 2 {
        let audio = files.count == 2 ? files[1].path : nil
        let ext = audio == nil && first.pathExtension == "m4a" ? "m4a" : "mp4"
        output = folder.appendingPathComponent("merged." + ext)
        try Task.checkCancellation()
        let result = CDRemux(first.path, audio, output.path) { Task.isCancelled ? 1 : 0 }
        try Task.checkCancellation()
        if result == -ENOSPC { throw SaveError.storage }
        guard result >= 0 else { throw SaveError.format }
    }
    let asset = AVURLAsset(url: output)
    guard let tracks = try? await asset.load(.tracks),
          tracks.contains(where: { $0.mediaType == .video || $0.mediaType == .audio })
    else { throw SaveError.format }
    // Pieces that do not fit together can end up as a file that is much too short.
    if output != first, duration > 0, let length = try? await asset.load(.duration).seconds, length < duration * 0.9 - 2 {
        throw SaveError.format
    }
    return output
}

@MainActor
@Observable
final class Downloads {
    private(set) var files: [URL] = []
    private(set) var status = ""
    private(set) var percent: Int?
    private(set) var error: String?
    var busy: Bool { transfer != nil }

    private let manager = FileManager.default
    private let documents = URL.documentsDirectory
    private let staging = URL.temporaryDirectory.appendingPathComponent("ClipDock")
    private var transfer: Task<Void, Never>?
    private var grace: UIBackgroundTaskIdentifier = .invalid

    init() {
        // A force-quit can leave an unfinished transfer in the app's private temporary folder.
        try? manager.removeItem(at: staging)
        refresh()
    }

    func refresh() {
        do {
            let keys: Set<URLResourceKey> = [.isRegularFileKey, .contentModificationDateKey]
            let urls = try manager.contentsOfDirectory(at: documents, includingPropertiesForKeys: Array(keys),
                                                       options: [.skipsHiddenFiles])
            files = urls.compactMap { url -> (URL, Date)? in
                guard let values = try? url.resourceValues(forKeys: keys), values.isRegularFile == true else { return nil }
                return (url, values.contentModificationDate ?? .distantPast)
            }.sorted { $0.1 > $1.1 }.map { $0.0 }
        } catch {
            self.error = SaveError.storage.localizedDescription
        }
    }

    func paste(_ text: String) {
        guard !busy else { return }
        guard let place = linkText(in: text), let link = URL(string: place),
              let host = link.host, !host.isEmpty, link.user == nil, link.password == nil else {
            error = String(localized: "Copy an HTTP or HTTPS link to a video page or a video or audio file.")
            return
        }
        error = nil
        status = String(localized: "Checking link…")
        percent = nil
        // The screen locks after half a minute otherwise, and a locked iPhone ends the transfer.
        UIApplication.shared.isIdleTimerDisabled = true
        transfer = Task { await save(link) }
    }

    // With another app in front iOS lets a transfer go on for about half a minute, each time the app is left.
    func left() {
        guard busy, grace == .invalid else { return }
        grace = UIApplication.shared.beginBackgroundTask { [weak self] in self?.endGrace() }
    }

    func returned() {
        endGrace()
        refresh()
    }

    private func endGrace() {
        guard grace != .invalid else { return }
        UIApplication.shared.endBackgroundTask(grace)
        grace = .invalid
    }

    func cancel() {
        transfer?.cancel()
        status = String(localized: "Cancelling…")
    }

    private func save(_ link: URL) async {
        guard let task = transfer else { return }
        let folder = staging.appendingPathComponent(UUID().uuidString)
        defer {
            try? manager.removeItem(at: folder)
            transfer = nil
            UIApplication.shared.isIdleTimerDisabled = false
            endGrace()
        }
        do {
            try manager.createDirectory(at: folder, withIntermediateDirectories: true)
            let media = try await fetchMedia(link, into: folder, task: task) { value in
                self.percent = value < 0 ? nil : value
                if value >= 0 { self.status = String(localized: "Downloading…") }
            }
            status = String(localized: "Checking file…")
            percent = nil
            let tracks = (media.files ?? []).map { folder.appendingPathComponent($0) }
            let result = try await finishedMedia(tracks, in: folder, remux: media.remux == true,
                                                 duration: media.lengths?.max() ?? 0)
            try Task.checkCancellation()
            try store(result, title: media.title ?? "ClipDock")
            refresh()
        } catch {
            if !Task.isCancelled {
                self.error = (error as? SaveError ?? .storage).localizedDescription
            }
        }
    }

    private func store(_ source: URL, title: String) throws {
        let invalid = CharacterSet(charactersIn: "/:\\").union(.controlCharacters)
        var name = title.components(separatedBy: invalid).joined(separator: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines.union(CharacterSet(charactersIn: ".")))
        if name.isEmpty { name = "ClipDock" }
        while name.utf8.count > 180 { name.removeLast() }
        if name.isEmpty { name = "ClipDock" }
        var number = 1
        while true {
            let suffix = number == 1 ? "" : " (\(number))"
            let destination = documents.appendingPathComponent(name + suffix).appendingPathExtension(source.pathExtension)
            do {
                try manager.moveItem(at: source, to: destination)
                return
            } catch CocoaError.fileWriteFileExists {
                number += 1
            }
        }
    }
}
