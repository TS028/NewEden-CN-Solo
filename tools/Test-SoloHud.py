"""Headless smoke test of actual Build 3662168 bytecode with CarbonUI/remote stand-ins. Never launch a client."""
import hashlib
import runpy
import sys
import tempfile
import zipfile
import zlib
from pathlib import Path

PY27_TEST = r"""
import sys, marshal
def stub(name):
    if name in sys.modules:
        return sys.modules[name]
    obj = type(sys)(name)
    sys.modules[name] = obj
    if '.' in name:
        setattr(stub(name.rsplit('.',1)[0]),name.rsplit('.',1)[1],obj)
    return obj

class Box(object):
    def __init__(self, **kw):
        self.children = []
        self.destroyed = False
        self.display = kw.get('state') != 'UI_HIDDEN'
        self.__dict__.update(kw)
        if 'parent' in kw:
            self.parent.children.append(self)
    def Flush(self):
        self.children = []
    def SetRGBA(self,*args):
        self.rgba = args
    def IsMinimized(self):
        return self.mini
    def Maximize(self):
        self.mini = False

u = stub('carbonui.uiconst')
for attr in 'CENTERBOTTOM CENTERLEFT CENTERRIGHT TOTOP TOALL CENTER UI_PICKCHILDREN UI_NORMAL UI_DISABLED UI_HIDDEN'.split():
    setattr(u,attr,attr)
stub('carbonui.primitives.fill').Fill = Box
stub('carbonui.primitives.container').Container = Box
stub('carbonui.control.scrollContainer').ScrollContainer = Box
stub('eve.client.script.ui.control.eveLabel').EveLabelMedium = Box
stub('eve.common.lib.appConst').accountingKeyCash = 1000
stub('eve.client.script.ui.shared.neocom.wallet.walletConst').PANEL_PERSONALISK = 'isk'
notes, tasks, opened, requests = [], [], [], []
stub('log').LogException = notes.append
stub('blue').pyos = Box(synchro=Box(SleepWallclock=lambda n: None))
stub('uthread').new = lambda *args: tasks.append(args)
session = Box(charid=91,shipid=123,stationid=None,structureid=None)
state = {91: False, 92: True}
class Remote(object):
    fail = False
    change = False
    secondary = False
    def RemoteSvc(self,name):
        assert name in ('account','edenAutoFire')
        return self
    def GetService(self,name):
        return self
    def GetEnabled(self,pilot):
        if self.fail:
            raise ValueError()
        if self.change:
            session.charid = 92
        return state[pilot]
    def SetEnabled(self,pilot,value):
        assert pilot == session.charid
        requests.append((pilot, value))
        state[pilot] = value
        return self.GetEnabled(pilot)
    def IsCurrentViewSecondary(self):
        return self.secondary
    def GetCashBalance(self, flag):
        assert flag==0
        return 303518627686.32
    def GetTransactions(self,*args):
        assert args == (1000,None,None,False)
        return [Box(entryTypeID=141,amount=-30.,balance=200.,transactionDate=134430210937054397L)]*41 + [Box()]
    def GetRefTypeKeyByID(self,entry):
        return Box(entryTypeName=u'Trade')

sm = Remote()
hud = stub('eden_solo_hud')
hud.session, hud.sm = session, sm
exec marshal.loads(open('hud', 'rb').read()[8:]) in hud.__dict__
ui = Box(hudContainer=Box())
hud.mount(ui)
hud.mount(ui)
switch = ui.hudContainer.edenSwitch
button = switch.button
assert button.surface.bgParent is button and button.caption.idx == 0 and button.caption.state == u.UI_DISABLED
assert len(ui.hudContainer.children)==1 and button.state == u.UI_NORMAL
assert switch.value is None and u'\u540c\u6b65' in button.caption.text
switch.sync()
assert switch.value is False and u'\u5173' in button.caption.text
base = button.surface.rgba
button.OnClick()
assert requests == [(91, True)] and switch.value is True and button.surface.rgba != base
assert u'\u5f00' in button.caption.text and u'\u81ea\u52a8\u96c6\u706b' in button.caption.text
button.OnClick()
assert not switch.value and button.surface.rgba == base
sm.fail = True
switch.sync()
assert switch.value is None
button.OnClick()
assert len(requests) == 2
sm.fail = False
sm.change = True
switch.sync()
assert switch.value is None and session.charid == 92
sm.change = False
switch.sync()
assert switch.value
session.shipid = 456
button.OnClick()
assert len(requests) == 2 and switch.owner == (92,456)
button.destroyed = True
switch.sync()
hud.mount(ui)
assert ui.hudContainer.edenSwitch is not switch
tasks[:] = []
dock = stub('eve.client.script.ui.shared.dockedUI')
lobby = stub('eve.client.script.ui.shared.dockedUI.lobbyWnd')
dock.OpenLobbyWnd = lambda: opened.append(Box(mini=True,display=False))
lobby.LobbyWnd = Box(GetIfOpen=lambda: opened[-1] if opened else None)
def run():
    f = tasks.pop(0)
    f[0](*f[1:])
session.stationid=60003760
hud.after_session()
hud.after_session()
assert len(tasks)==1
run()
assert len(opened)==1 and opened[-1].display and not opened[-1].mini
session.stationid=None
session.structureid=2000000000933L
hud.after_session()
session.structureid=None
hud.after_session()
run()
assert len(opened)==1
session.structureid=2000000000933L
hud.after_session()
opened[-1].destroyed=True
run()
assert len(opened)==2
sm.secondary=True
session.structureid+=1
hud.after_session()
run()
assert len(opened)==2
panel = Box()
hud.journal(panel,True)
report = panel.edenJournal
assert report.sheet.display and len(report.rows)==42 and len(report.body.children)==2, notes
assert '303,518,627,686.32' in report.balance.text
assert len(report.body.children[-1].children)==40
assert 'Trade' in report.body.children[-1].children[0].text, report.body.children[-1].children[0].text.encode('unicode_escape')
report.page = 1
report.show()
assert len(report.body.children[-1].children)==2
assert 'Trade' in report.body.children[-1].children[0].text
assert 'Trade' not in report.body.children[-1].children[1].text
report.open()
assert not report.sheet.display
assert not notes, notes
# Execute the actual Python 2 wrapper paths with native calls replaced by an inert probe.
def wrapper(name, action):
    g = dict(session=session, sm=sm, action=action)
    exec compile(adapters[name], 'test-adapter', 'exec') in g
    return g[name]
def crash(*args, **kwargs):
    raise ValueError()
assert wrapper('OnOpenView', lambda x,**kw: 17)(ui, hello=True) == 17
bad = Box(panelID='isk')
wrapper('OnTabSelect', crash)(bad)
assert bad.edenJournal.sheet.display
bad.edenJournal.toggle.OnClick()
assert bad.edenJournal.sheet.display
busy = Box(panelID='isk',_edenLoading=True)
wrapper('OnTabSelect',crash)(busy)
assert not hasattr(busy,'edenJournal')
corp = Box(panelID='corp')
assert wrapper('OnTabSelect',lambda x: 5)(corp)==5 and not hasattr(corp,'edenJournal')
assert len(notes)==1
open('passed','w').write('PASS')
"""


def test(root, code):
    build = runpy.run_path(str(Path(__file__).with_name('Build-SoloHud.py')))
    with tempfile.TemporaryDirectory() as tmp, zipfile.ZipFile(root/'tq/code.ccp') as src, zipfile.ZipFile(code) as result:
        assert hashlib.sha256((root/'tq/code.ccp').read_bytes()).hexdigest()==build['COMPILER']['PINNED_SHA256']
        assert result.namelist() == src.namelist() + ['eden_solo_hud.pyj']
        changed = [a.filename for a,b in zip(src.infolist(),result.infolist()) if src.read(a)!=result.read(b)]
        assert sorted(changed)==sorted(build['WRAPPERS'])
        work = Path(tmp)
        (work/'hud').write_bytes(zlib.decompress(result.read('eden_solo_hud.pyj')))
        adapters = {}
        for file, (name, wrapper) in build['WRAPPERS'].items():
            if not file.endswith('overviewPanel.pyj'):
                adapters[name] = wrapper.replace('        pass\n', '        return action(self, **kwargs)\n'
                                                  if name == 'OnOpenView' else '        return action(self)\n')
        src = 'adapters = ' + repr(adapters) + '\n' + PY27_TEST
        build['COMPILER']['run_compiler'](root, work, src, None)
        assert (work/'passed').read_text()=='PASS'
        print('PASS: %d stock entries compared, %d wrappers, one HUD module; real Python 2.7 runtime with UI/RPC doubles' %
              (len(result.infolist()) - 1, len(changed)))


if __name__ == '__main__':
    test(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
