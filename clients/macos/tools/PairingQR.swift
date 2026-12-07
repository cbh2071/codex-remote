import AppKit
import AVFoundation
import Vision

// Only the selected image or locally captured frame is decoded. Output is read on a private pipe.
func readImage(_ url: URL) throws -> String? {
    let request = VNDetectBarcodesRequest()
    request.symbologies = [.qr]
    try VNImageRequestHandler(url: url).perform([request])
    return request.results?.first?.payloadStringValue
}

final class Scanner: NSObject, AVCaptureMetadataOutputObjectsDelegate, NSWindowDelegate {
    let session = AVCaptureSession()
    var window: NSWindow?
    func start() {
        guard let device = AVCaptureDevice.default(for: .video),
              let input = try? AVCaptureDeviceInput(device: device), session.canAddInput(input) else { exit(3) }
        session.addInput(input)
        let output = AVCaptureMetadataOutput()
        guard session.canAddOutput(output) else { exit(3) }
        session.addOutput(output)
        output.setMetadataObjectsDelegate(self, queue: .main)
        guard output.availableMetadataObjectTypes.contains(.qr) else { exit(3) }
        output.metadataObjectTypes = [.qr]
        let win = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 480, height: 350),
                           styleMask: [.titled, .closable], backing: .buffered, defer: false)
        win.title = "扫描 Windows 随行配对码"
        let preview = AVCaptureVideoPreviewLayer(session: session)
        preview.videoGravity = .resizeAspectFill
        win.contentView?.wantsLayer = true
        win.contentView?.layer = preview
        win.center()
        win.delegate = self
        window = win
        win.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
        DispatchQueue.global(qos: .userInitiated).async { self.session.startRunning() }
    }
    func windowWillClose(_ notification: Notification) { exit(2) }
    func metadataOutput(_ output: AVCaptureMetadataOutput, didOutput items: [AVMetadataObject],
                        from connection: AVCaptureConnection) {
        for case let qr as AVMetadataMachineReadableCodeObject in items {
            if let value = qr.stringValue { print(value); exit(0) }
        }
    }
}

if CommandLine.arguments.count == 2 {
    guard let value = try? readImage(URL(fileURLWithPath: CommandLine.arguments[1])) else { exit(1) }
    print(value)
} else {
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    let scanner = Scanner()
    AVCaptureDevice.requestAccess(for: .video) { allowed in
        guard allowed else { exit(3) }
        DispatchQueue.main.async { scanner.start() }
    }
    app.run()
}
