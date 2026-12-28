import AppKit
import SwiftUI

private enum VersionFilter: CaseIterable, Identifiable {
    case releases, snapshots, historical, all
    var id: Self { self }
    var title: LocalizedStringKey {
        switch self { case .releases: "Релизы"; case .snapshots: "Снапшоты"; case .historical: "История"; case .all: "Все" }
    }
    func includes(_ version: MinecraftVersion) -> Bool {
        switch self {
        case .releases: version.type == "release"
        case .snapshots: version.type == "snapshot"
        case .historical: version.type == "old_alpha" || version.type == "old_beta"
        case .all: true
        }
    }
}

struct InstanceCreationView: View {
    @Environment(InstallationCoordinator.self) private var installations
    @Environment(\.dismiss) private var dismiss
    let onCreated: () -> Void
    @State private var draft = InstanceDraft()
    @State private var catalog: MinecraftCatalog?
    @State private var catalogError: String?
    @State private var filter = VersionFilter.releases
    @State private var search = ""
    @State private var selectedID = ""
    @State private var prepared: PreparedInstallation?
    @State private var checking = false
    @State private var compatibilityError: String?
    @State private var unsupported = false
    @State private var advanced = false
    @State private var parametersValid = true
    @State private var cancelConfirmation = false
    @State private var saveError: String?
    @State private var saving = false
    @State private var loaders: [LoaderVersion] = []
    @State private var api: FabricAPIDescriptor?
    @State private var selectedLoader = ""
    @State private var loaderProfile: LoaderProfile?
    @State private var loaderChecking = false
    @State private var profileChecking = false
    @State private var loaderError: String?
    @State private var profileError: String?
    @State private var loaderRetry = UUID()
    @State private var checkedLoaderKey = ""
    @State private var checkedProfileKey = ""

    private var loaderKey: String { "\(draft.modLoader.rawValue):\(selectedID):\(prepared?.version.id ?? ""):\(loaderRetry)" }
    private var profileKey: String { "\(loaderKey):\(selectedLoader)" }
    private var loaderReady: Bool { draft.modLoader == .vanilla || (checkedLoaderKey == loaderKey && loaders.contains { $0.version == selectedLoader } && (draft.modLoader.isForge || (checkedProfileKey == profileKey && loaderProfile != nil)) && !loaderChecking && !profileChecking && loaderError == nil && profileError == nil) }

    private var versions: [MinecraftVersion] {
        (catalog?.versions ?? []).filter { filter.includes($0) && (search.isEmpty || $0.id.localizedCaseInsensitiveContains(search)) }
    }
    private var nameError: String? {
        do { _ = try installations.store.validateName(draft.name); return nil }
        catch { return error.localizedDescription }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            Text("Новая сборка").font(.system(size: 30, weight: .bold))
            ScrollView {
                VStack(alignment: .leading, spacing: 24) {
                    InstanceIconPicker(draft: $draft)
                    VStack(alignment: .leading, spacing: 8) {
                        HStack { Text("Название").font(.headline); Spacer(); Text("\(draft.name.count)/60").font(.caption).foregroundStyle(.secondary) }
                        TextField("Например, My Vanilla Pack", text: $draft.name).textFieldStyle(.roundedBorder).accessibilityLabel("Название сборки")
                        Text(nameError ?? String(appLocalized: "Пробелы в имени папки будут заменены на _."))
                            .font(.caption).foregroundStyle(nameError != nil && !draft.name.isEmpty ? Color.shu : .secondary)
                    }
                    VStack(alignment: .leading, spacing: 12) {
                        Text("Версия Minecraft").font(.headline)
                        if let catalogError {
                            Text(catalogError).font(.callout).foregroundStyle(Color.shu)
                            Button("Повторить загрузку каталога") { Task { await loadCatalog() } }.buttonStyle(.glass)
                        } else if catalog == nil {
                            ProgressView("Загружаем версии…")
                        } else {
                            Picker("Тип версий", selection: $filter) {
                                ForEach(VersionFilter.allCases) { Text($0.title).tag($0) }
                            }.pickerStyle(.segmented).labelsHidden()
                            TextField("Поиск версии", text: $search).textFieldStyle(.roundedBorder)
                            if versions.isEmpty { Text("Версии не найдены.").foregroundStyle(.secondary) }
                            else {
                                Picker("Версия", selection: $selectedID) {
                                    ForEach(versions) { Text($0.id).tag($0.id) }
                                }.pickerStyle(.menu)
                            }
                            if checking { ProgressView("Проверяем совместимость с вашим Mac…").font(.callout) }
                            if let prepared { Label("Поддерживается · Java \(prepared.manifest.java.majorVersion)", systemImage: "checkmark.circle.fill").font(.callout).foregroundStyle(.secondary) }
                            if let compatibilityError {
                                Text(compatibilityError).font(.callout).foregroundStyle(Color.shu)
                                if !unsupported { Button("Повторить проверку") { Task { await checkCompatibility() } }.buttonStyle(.glass) }
                            }
                        }
                    }
                    VStack(alignment: .leading, spacing: 8) {
                        Text("Загрузчик модов").font(.headline)
                        Picker("Загрузчик", selection: $draft.modLoader) {
                            Text("Vanilla — без загрузчика").tag(ModLoader.vanilla)
                            ForEach(ModLoader.allCases.filter { $0 != .vanilla && $0.supports(selectedID) }, id: \.self) { kind in
                                Text(verbatim: kind.title).tag(kind)
                            }
                        }
                        .onChange(of: selectedID) {
                            if !draft.modLoader.supports(selectedID) { draft.modLoader = .vanilla }
                        }
                        if draft.modLoader != .vanilla {
                            if loaderChecking { ProgressView("Получаем версии загрузчика…").font(.callout) }
                            if !loaders.isEmpty, checkedLoaderKey == loaderKey {
                                Picker("Версия загрузчика", selection: $selectedLoader) {
                                    ForEach(loaders) { loader in
                                        (loader.recommended ? Text("\(loader.version) — рекомендуется") : Text(verbatim: loader.version)).tag(loader.version)
                                    }
                                }.pickerStyle(.menu)
                            }
                            if let api, draft.modLoader == .fabric {
                                Text("Fabric API \(api.version)\(api.channel == "release" ? "" : " · \(api.channel)") установится автоматически.")
                                    .font(.caption).foregroundStyle(.secondary)
                            }
                            if profileChecking { ProgressView("Проверяем профиль загрузчика…").font(.callout) }
                            if let error = loaderError ?? profileError {
                                Text(error).font(.callout).foregroundStyle(Color.shu)
                                Button("Повторить проверку") { loaderRetry = UUID() }.buttonStyle(.glass).disabled(loaderChecking || profileChecking)
                            }
                            if draft.modLoader == .fabric {
                                Text("Fabric API заранее скачивается в кэш для проверки совместимости. Установка сборки начнётся после сохранения.")
                                    .font(.caption).foregroundStyle(.secondary)
                            }
                        }
                    }
                    VStack(alignment: .leading, spacing: 0) {
                        Button {
                            withAnimation { advanced.toggle() }
                        } label: {
                            HStack(spacing: 10) {
                                Image(systemName: advanced ? "chevron.down" : "chevron.right")
                                    .font(.system(size: 12, weight: .semibold))
                                    .foregroundStyle(.secondary)
                                Text("Дополнительные настройки")
                                Spacer(minLength: 0)
                            }
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)

                        if advanced {
                            InstanceParametersEditor(draft: $draft, isValid: $parametersValid, manifest: prepared?.manifest, fabric: loaderProfile)
                                .padding(.top, 16)
                        }
                    }
                    if let saveError { Text(saveError).foregroundStyle(Color.shu).font(.callout) }
                }.padding(.horizontal, 2).padding(.top, 6).padding(.bottom, 4)
            }
            HStack {
                Text("Java, игра и загрузчик установятся в фоне.").font(.caption).foregroundStyle(.secondary)
                Spacer()
                Button("Отмена") { cancelConfirmation = true }.buttonStyle(.glass).keyboardShortcut(.cancelAction)
                Button("Сохранить сборку", action: save).buttonStyle(.glassProminent).tint(.sakuraDeep)
                    .keyboardShortcut(.defaultAction)
                    .disabled(saving || prepared == nil || checking || nameError != nil || !parametersValid || !loaderReady)
            }
        }
        .padding(28).frame(width: 660, height: 500)
        .interactiveDismissDisabled()
        .background { CreationDismissGuard { cancelConfirmation = true } }
        .alert("Отменить создание сборки?", isPresented: $cancelConfirmation) {
            Button("Продолжить создание", role: .cancel) {}
            Button("Отменить создание", role: .destructive) { dismiss() }
        } message: { Text("Название, иконка и выбранные параметры не будут сохранены.") }
        .task { await loadCatalog() }
        .task(id: selectedID) { await checkCompatibility() }
        .task(id: loaderKey) { await checkLoader() }
        .task(id: profileKey) { await loadLoaderProfile() }
        .onChange(of: filter) { selectVisibleVersion() }
        .onChange(of: search) { selectVisibleVersion() }
    }

    private func selectVisibleVersion() {
        if !versions.contains(where: { $0.id == selectedID }) { selectedID = versions.first?.id ?? "" }
    }
    private func loadCatalog() async {
        catalogError = nil
        do {
            let result = try await installations.client.catalog()
            guard !Task.isCancelled else { return }
            catalog = result
            selectedID = result.latest["release"] ?? result.versions.first?.id ?? ""
        } catch { if !Task.isCancelled { catalogError = error.localizedDescription } }
    }
    private func checkCompatibility() async {
        prepared = nil; compatibilityError = nil; unsupported = false
        guard let version = catalog?.versions.first(where: { $0.id == selectedID }) else { checking = false; return }
        checking = true
        do {
            let result = try await installations.client.prepare(version)
            guard !Task.isCancelled, selectedID == version.id else { return }
            prepared = result; checking = false
        } catch {
            guard !Task.isCancelled, selectedID == version.id else { return }
            compatibilityError = error.localizedDescription
            if case MojangError.unsupported = error { unsupported = true }
            checking = false
        }
    }
    private func save() {
        guard let prepared, prepared.version.id == selectedID, !saving, parametersValid, loaderReady else { return }
        draft.fabricConfiguration = draft.modLoader == .vanilla ? nil : .init(loaderVersion: selectedLoader, api: api, kind: draft.modLoader)
        saving = true
        do {
            _ = try installations.store.create(draft, versionID: prepared.version.id, metadataURL: prepared.version.url.absoluteString, metadataSHA1: prepared.version.sha1, javaMajorVersion: prepared.manifest.java.majorVersion, legacyTexturepacks: prepared.manifest.legacyTexturepacks)
            installations.scheduleQueuedInstallations()
            onCreated()
            dismiss()
        } catch { saveError = error.localizedDescription; saving = false }
    }

    private func checkLoader() async {
        let key = loaderKey
        loaders = []; api = nil; selectedLoader = ""; loaderProfile = nil; loaderError = nil; profileError = nil
        loaderChecking = false
        guard draft.modLoader != .vanilla, let prepared, prepared.version.id == selectedID else { return }
        loaderChecking = true
        do {
            let available: [LoaderVersion]
            var selectedAPI: FabricAPIDescriptor?
            if draft.modLoader == .fabric {
                let result = try await installations.fabricClient.prepare(minecraft: selectedID, java: prepared.manifest.java.majorVersion)
                available = result.loaders
                selectedAPI = result.api
            } else {
                available = try await installations.fabricClient.loaderVersions(minecraft: selectedID, kind: draft.modLoader)
            }
            guard !Task.isCancelled, loaderKey == key else { return }
            guard !available.isEmpty else { throw MojangError.unsupported(String(appLocalized: "Для этой версии Minecraft нет совместимого загрузчика.")) }
            loaders = available
            api = selectedAPI
            checkedLoaderKey = key
            selectedLoader = available.first(where: \.recommended)?.version ?? available[0].version
            loaderChecking = false
        } catch {
            guard !Task.isCancelled, loaderKey == key else { return }
            loaderError = error.localizedDescription; loaderChecking = false
        }
    }

    private func loadLoaderProfile() async {
        let key = profileKey
        loaderProfile = nil; profileError = nil; profileChecking = false
        guard !draft.modLoader.isForge, draft.modLoader != .vanilla, checkedLoaderKey == loaderKey, !loaders.isEmpty, !selectedLoader.isEmpty else { return }
        profileChecking = true
        do {
            let (profile, _) = try await installations.fabricClient.profile(minecraft: selectedID, loader: selectedLoader, kind: draft.modLoader)
            guard !Task.isCancelled, profileKey == key else { return }
            loaderProfile = profile; checkedProfileKey = key; profileChecking = false
        } catch {
            guard !Task.isCancelled, profileKey == key else { return }
            profileError = error.localizedDescription; profileChecking = false
        }
    }
}

/// Локальный монитор перехватывает Escape/Cmd+W до системного закрытия окна.
private struct CreationDismissGuard: NSViewRepresentable {
    let cancel: () -> Void
    func makeNSView(context: Context) -> MonitorView { let view = MonitorView(); view.cancel = cancel; return view }
    func updateNSView(_ view: MonitorView, context: Context) { view.cancel = cancel }
    static func dismantleNSView(_ view: MonitorView, coordinator: ()) { view.stop() }

    final class MonitorView: NSView {
        var cancel: (() -> Void)?
        private var monitor: Any?
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            stop()
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
                guard let self, let window = self.window, event.window === window || event.window === window.sheetParent else { return event }
                let closeShortcut = event.modifierFlags.contains(.command) && (event.characters?.lowercased() == "w" || event.charactersIgnoringModifiers?.lowercased() == "w")
                if event.keyCode == 53 || closeShortcut {
                    self.cancel?(); return nil
                }
                return event
            }
        }
        func stop() { if let monitor { NSEvent.removeMonitor(monitor); self.monitor = nil } }
    }
}
