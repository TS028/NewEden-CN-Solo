"""Compile only the local HUD, dock and personal-ISK adapters using Eden's pinned build compiler."""
import argparse
import hashlib
from pathlib import Path
import runpy
import tempfile
import warnings
import zipfile
import zlib


COMPILER = runpy.run_path(str(Path(__file__).with_name('Build-SkillClient.py')))
UI = 'eve/client/script/ui/'
WALLET = UI + 'shared/neocom/wallet/panels/'
WRAPPERS = {
    UI + 'inflight/shipHud/shipUI.pyj': ('OnOpenView', """
def OnOpenView(self, **kwargs):
    def _eden_original(self, **kwargs):
        pass
    result = _eden_original(self, **kwargs)
    try:
        import eden_solo_hud
        eden_solo_hud.mount(self)
    except Exception:
        import log
        log.LogException('Eden HUD mount')
    return result
"""),
    UI + 'services/sessionChangeWindowOpener.pyj': ('OnSessionChanged', """
def OnSessionChanged():
    def _eden_original():
        pass
    try:
        return _eden_original()
    finally:
        try:
            import eden_solo_hud
            eden_solo_hud.after_session()
        except Exception:
            import log
            log.LogException('Eden lobby check')
"""),
    WALLET + 'personal/personalWalletPanel.pyj': ('Load', """
def Load(self, *args):
    def _eden_original(self, *args):
        pass
    try:
        result = _eden_original(self, *args)
    except Exception:
        import log
        log.LogException('Eden native personal wallet load')
        self._edenNativeFailed = True
        import eden_solo_hud
        eden_solo_hud.journal(self, True)
        return
    try:
        import eden_solo_hud
        eden_solo_hud.check_personal(self)
    except Exception:
        import log
        log.LogException('Eden personal selection check')
    return result
"""),
    WALLET + 'ISKPanel.pyj': ('OnTabSelect', """
def OnTabSelect(self):
    def _eden_original(self):
        pass
    from eve.client.script.ui.shared.neocom.wallet import walletConst
    if self.panelID != walletConst.PANEL_PERSONALISK:
        return _eden_original(self)
    if getattr(self, '_edenLoading', False):
        return
    self._edenLoading = True
    failed = False
    try:
        if not getattr(self, '_edenNativeFailed', False):
            _eden_original(self)
    except Exception:
        import log
        log.LogException('Eden native ISK tab load')
        self._edenNativeFailed = True
        failed = True
    finally:
        self._edenLoading = False
    try:
        import eden_solo_hud
        eden_solo_hud.journal(self, failed or getattr(self, '_edenNativeFailed', False))
    except Exception:
        import log
        log.LogException('Eden personal journal')
"""),
    WALLET + 'personal/overviewPanel.pyj': ('OnTabSelect', """
def OnTabSelect(self):
    def _eden_original(self):
        pass
    try:
        return _eden_original(self)
    except Exception:
        import log
        log.LogException('Eden wallet overview unavailable')
        import eden_solo_hud
        eden_solo_hud.journal(self.parent, True)
"""),
}


def build(root, output):
    root = root.resolve()
    output = output.resolve()
    if output.is_relative_to(root) or not (root / '.eden-client-ready').is_file():
        raise ValueError('Choose an isolated development client and a separate output directory')
    original = root / 'tq/code.ccp'
    if hashlib.sha256(original.read_bytes()).hexdigest() != COMPILER['PINNED_SHA256']:
        raise ValueError('Build from an unchanged build 3662168 archive')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp, zipfile.ZipFile(original) as archive:
        work = Path(tmp)
        jobs = []
        files = {}
        for i, (name, (function, adapter)) in enumerate(WRAPPERS.items()):
            source = files[name] = work / ('source-' + str(i))
            source.write_bytes(zlib.decompress(archive.read(name)))
            jobs.append((source.name, function, adapter))
        extra = 'eden_solo_hud.pyj'
        if extra in archive.namelist():
            raise ValueError('HUD module already present')
        module = Path(__file__).with_name('eden_solo_hud.py').read_text(encoding='utf-8').replace('# coding: utf-8', '').encode('ascii', 'backslashreplace')
        inputs = dict(EXTERNAL_COMPILER=False, JOBS=jobs, MODULE_SOURCE=module,
                      MODULE_OUTPUT=extra, EXTRA_COMPILATIONS=[])
        worker = ''.join(k + ' = ' + repr(v) + '\n' for k, v in inputs.items())
        worker += COMPILER['COMPILATION_WORKER']
        worker += """
def walk(c):
    yield c
    for child in c.co_consts:
        if hasattr(child, 'co_code'):
            for node in walk(child):
                yield node
for path, name, source in JOBS:
    code = marshal.loads(open(path,'rb').read()[8:])
    wrapper, native = [node for node in walk(code) if node.co_name == name]
    assert wrapper.co_argcount == native.co_argcount and wrapper.co_flags & 12 == native.co_flags & 12
    assert not wrapper.co_freevars and not native.co_freevars
"""
        COMPILER['run_compiler'](root, work, worker, None)
        with zipfile.ZipFile(output, 'w') as result, warnings.catch_warnings():
            # The stock archive has duplicate filenames. Copy the actual entries, preserving order and payload.
            warnings.filterwarnings('ignore', message='Duplicate name:', category=UserWarning)
            for info in archive.infolist() + [zipfile.ZipInfo(extra)]:
                name = info.filename
                if name == extra:
                    data = zlib.compress((work / name).read_bytes())
                elif name in files:
                    data = zlib.compress(files[name].read_bytes())
                else:
                    data = archive.read(info)
                result.writestr(zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0)), data)
    print(hashlib.sha256(output.read_bytes()).hexdigest().upper(), output)


if __name__ == '__main__':
    cli = argparse.ArgumentParser()
    cli.add_argument('client', type=Path)
    cli.add_argument('output', type=Path)
    args = cli.parse_args()
    build(args.client, args.output)
