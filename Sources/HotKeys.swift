// 全体で効くキーボードショートカット (他のアプリが前面でも反応する)
// Stream Deck の「ホットキー」アクションから送れば、ボタンひとつで操作できる。
// Carbon の RegisterEventHotKey を使うので、アクセシビリティの許可は不要

import Carbon

final class HotKeys {
    /// すべて ⌃⌥⌘ との組み合わせにする (他のアプリのショートカットと重なりにくい)
    static let modifiers = UInt32(controlKey | optionKey | cmdKey)
    static let modifierSymbols = "⌃⌥⌘"

    private var refs: [UInt32: EventHotKeyRef] = [:]
    private var actions: [UInt32: () -> Void] = [:]
    private var nextID: UInt32 = 1
    private var handlerRef: EventHandlerRef?

    init() {
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, event, user in
            guard let event, let user else { return OSStatus(eventNotHandledErr) }
            var id = EventHotKeyID()
            GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                              nil, MemoryLayout<EventHotKeyID>.size, nil, &id)
            let me = Unmanaged<HotKeys>.fromOpaque(user).takeUnretainedValue()
            DispatchQueue.main.async { me.actions[id.id]?() }
            return noErr
        }, 1, &spec, Unmanaged.passUnretained(self).toOpaque(), &handlerRef)
    }

    deinit {
        refs.values.forEach { UnregisterEventHotKey($0) }
        if let handlerRef { RemoveEventHandler(handlerRef) }
    }

    /// ⌃⌥⌘ + keyCode に動作を割り当てる。他のアプリが使っていて登録できなければ false
    @discardableResult
    func register(keyCode: Int, _ action: @escaping () -> Void) -> Bool {
        register(keyCode: keyCode, modifiers: Self.modifiers, action) != nil
    }

    /// 修飾キー (Carbon の controlKey など。0 なら修飾キーなし) + keyCode に動作を割り当てる。
    /// 登録できたら、外すときに使う番号を返す
    func register(keyCode: Int, modifiers: UInt32, _ action: @escaping () -> Void) -> UInt32? {
        let id = nextID
        var ref: EventHotKeyRef?
        let status = RegisterEventHotKey(UInt32(keyCode), modifiers,
                                         EventHotKeyID(signature: OSType(0x4E47_4248), id: id), // 'NGBH'
                                         GetApplicationEventTarget(), 0, &ref)
        guard status == noErr, let ref else { return nil }
        nextID += 1
        refs[id] = ref
        actions[id] = action
        return id
    }

    /// register(keyCode:modifiers:_:) で登録したキーを外す
    func unregister(_ id: UInt32) {
        if let ref = refs.removeValue(forKey: id) { UnregisterEventHotKey(ref) }
        actions[id] = nil
    }
}
