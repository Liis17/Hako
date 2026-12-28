import SwiftUI

/// Выбор новой версии игры и загрузчика, проверка контента и подтверждение смены версии сборки.
struct InstanceVersionChangeView: View {
    let instance: GameInstance
    @Environment(InstallationCoordinator.self) private var installations
    @Environment(InstanceContentController.self) private var content
    @Environment(\.dismiss) private var dismiss
    @State private var catalog: MinecraftCatalog?
    @State private var snapshots = false
    @State private var selectedID = ""
    @State private var prepared: PreparedInstallation?
    @State private var loaders: [LoaderVersion] = []
    @State private var selectedLoader = ""
    @State private var loading = false
    @State private var working: LocalizedStringKey?
    @State private var error: String?
    @State private var plan: VersionChangePlan?
    @State private var result: VersionChangeResult?

    private var hasLoader: Bool { instance.modLoader != .vanilla }
    private var currentLoader: String? { try? instance.fabricConfiguration()?.loaderVersion }
    private var versions: [MinecraftVersion] {
        (catalog?.versions ?? []).filter { $0.type == "release" || (snapshots && $0.type == "snapshot") || $0.id == instance.versionID }
    }
    private var unchanged: Bool { selectedID == instance.versionID && (!hasLoader || selectedLoader == currentLoader) }
    private var downgrade: Bool {
        guard let all = catalog?.versions, let old = all.firstIndex(where: { $0.id == instance.versionID }),
              let new = all.firstIndex(where: { $0.id == selectedID }) else { return false }
        return new > old
    }
    private var canCheck: Bool {
        prepared?.version.id == selectedID && (!hasLoader || !selectedLoader.isEmpty) && !unchanged && !loading && working == nil
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            Text("Смена версии").font(.title2.bold())
            Text("Сейчас: Minecraft \(instance.versionID) · \(instance.loaderTitle)").foregroundStyle(.secondary)
            if let result { resultView(result) }
            else if let plan { review(plan) }
            else { picker }
            if let working {
                HStack(spacing: 10) { ProgressView().controlSize(.small); Text(working).font(.callout) }
            }
            if let error { Text(error).font(.callout).foregroundStyle(Color.shu).fixedSize(horizontal: false, vertical: true) }
            buttons
        }
        .padding(28)
        .frame(width: 620)
        .fixedSize(horizontal: false, vertical: true)
        .interactiveDismissDisabled(working != nil)
        .task { await loadCatalog() }
        .task(id: selectedID) { await prepare() }
        .onDisappear { plan?.discard() }
    }

    @ViewBuilder private var picker: some View {
        if catalog == nil {
            if error == nil { HStack(spacing: 10) { ProgressView().controlSize(.small); Text("Загружаем список версий…") } }
        } else {
            VStack(alignment: .leading, spacing: 12) {
                Picker("Версия игры", selection: $selectedID) {
                    ForEach(versions) { Text($0.id).tag($0.id) }
                }
                Toggle("Показывать снапшоты", isOn: $snapshots)
                if hasLoader {
                    Picker("Версия загрузчика", selection: $selectedLoader) {
                        ForEach(loaders) { Text(verbatim: $0.version).tag($0.version) }
                    }.disabled(loading || loaders.isEmpty)
                }
            }.disabled(working != nil)
            if loading { HStack(spacing: 10) { ProgressView().controlSize(.small); Text("Проверяем версию…").font(.callout) } }
            if downgrade { Label("Переход на более старую версию может повредить миры. Сделайте резервную копию.", systemImage: "exclamationmark.triangle.fill").font(.callout).foregroundStyle(Color.shu) }
        }
    }

    @ViewBuilder private func review(_ plan: VersionChangePlan) -> some View {
        let incompatible = plan.items.filter { $0.status == .incompatible }
        let updates = plan.items.filter { $0.status == .update }
        let unknown = plan.items.filter { $0.status == .unknown }
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                Text("Новая версия: Minecraft \(plan.version.id)").font(.headline)
                if let loader = plan.fabric?.loaderVersion { Text(verbatim: "\(instance.modLoader.title) \(loader)").foregroundStyle(.secondary) }
                if incompatible.isEmpty && unknown.isEmpty { Label("Проблем с совместимостью не найдено.", systemImage: "checkmark.circle").foregroundStyle(.secondary) }
                section("Несовместимы с новой версией", incompatible)
                section("Будут обновлены до совместимых версий", updates)
                section("Совместимость неизвестна — останутся включёнными", unknown)
                Text("После смены версии сборка будет установлена заново. Миры и настройки сохранятся.").font(.caption).foregroundStyle(.secondary)
            }.frame(maxWidth: .infinity, alignment: .leading)
        }.frame(maxHeight: 360)
    }

    @ViewBuilder private func section(_ title: LocalizedStringKey, _ items: [VersionChangeItem]) -> some View {
        if !items.isEmpty {
            VStack(alignment: .leading, spacing: 6) {
                Text(title).font(.callout.weight(.semibold))
                ForEach(items) { change in
                    HStack(spacing: 6) {
                        Text(kind(change.target)).foregroundStyle(.secondary)
                        Text(change.item.logicalName).lineLimit(1).truncationMode(.middle)
                        if let number = change.newVersionNumber { Text(verbatim: "→ \(number)").foregroundStyle(.secondary) }
                    }.font(.callout)
                }
            }
        }
    }

    private func kind(_ target: ModrinthInstallTarget) -> LocalizedStringKey {
        if let world = target.world { return "Датапак мира «\(world)»:" }
        return target == .mods ? "Мод:" : "Ресурспак:"
    }

    @ViewBuilder private func resultView(_ result: VersionChangeResult) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Label("Версия изменена. Сборка устанавливается заново.", systemImage: "checkmark.circle.fill")
            if result.updated > 0 { Text("Обновлено: \(result.updated)").foregroundStyle(.secondary) }
            if result.removed > 0 { Text("Перемещено в корзину: \(result.removed)").foregroundStyle(.secondary) }
            if result.disabled > 0 { Text("Отключено: \(result.disabled)").foregroundStyle(.secondary) }
        }
    }

    private var buttons: some View {
        HStack {
            if result != nil {
                Spacer()
                Button("Готово") { dismiss() }.buttonStyle(.glassProminent).tint(.sakuraDeep).keyboardShortcut(.defaultAction)
            } else {
                Button("Отмена") { dismiss() }.buttonStyle(.glass).keyboardShortcut(.cancelAction).disabled(working != nil)
                Spacer()
                if let plan {
                    if plan.hasIncompatible {
                        Button("Отключить несовместимые") { apply(.disable) }.buttonStyle(.glass).disabled(working != nil)
                        Button("Удалить несовместимые", role: .destructive) { apply(.remove) }.buttonStyle(.glassProminent).tint(Color.shu).disabled(working != nil)
                    } else {
                        Button("Обновить") { apply(.disable) }.buttonStyle(.glassProminent).tint(.sakuraDeep).keyboardShortcut(.defaultAction).disabled(working != nil)
                    }
                } else {
                    Button("Проверить") { check() }.buttonStyle(.glassProminent).tint(.sakuraDeep).keyboardShortcut(.defaultAction).disabled(!canCheck)
                }
            }
        }
    }

    private func loadCatalog() async {
        do {
            let result = try await installations.client.catalog()
            guard !Task.isCancelled else { return }
            catalog = result; selectedID = instance.versionID
        } catch { if !Task.isCancelled { self.error = error.localizedDescription } }
    }

    private func prepare() async {
        prepared = nil; loaders = []; selectedLoader = ""; error = nil
        guard let version = catalog?.versions.first(where: { $0.id == selectedID }) else { return }
        loading = true
        defer { if selectedID == version.id { loading = false } }
        do {
            let result = try await installations.client.prepare(version)
            guard !Task.isCancelled, selectedID == version.id else { return }
            if hasLoader {
                let available = try await content.versionChangeLoaders(instance, minecraft: version.id, java: result.manifest.java.majorVersion)
                guard !Task.isCancelled, selectedID == version.id else { return }
                guard !available.isEmpty else { throw MojangError.unsupported(String(appLocalized: "Для этой версии Minecraft нет совместимого загрузчика.")) }
                loaders = available
                selectedLoader = available.first(where: { $0.version == currentLoader })?.version ?? available.first(where: \.recommended)?.version ?? available.first?.version ?? ""
            }
            prepared = result
        } catch { if !Task.isCancelled, selectedID == version.id { self.error = error.localizedDescription } }
    }

    private func check() {
        guard let prepared, canCheck else { return }
        working = "Проверяем моды, ресурспаки и датапаки…"; error = nil
        Task {
            defer { working = nil }
            do { plan = try await content.planVersionChange(instance, version: prepared.version, manifest: prepared.manifest, loader: hasLoader ? selectedLoader : nil) }
            catch { self.error = error.localizedDescription }
        }
    }

    private func apply(_ action: VersionChangeIncompatibleAction) {
        guard let plan, working == nil else { return }
        working = "Меняем версию сборки…"; error = nil
        Task {
            defer { working = nil; installations.scheduleQueuedInstallations() }
            do {
                result = try await content.applyVersionChange(plan, to: instance, action: action)
                plan.discard(); self.plan = nil
            } catch { self.error = error.localizedDescription }
        }
    }
}
