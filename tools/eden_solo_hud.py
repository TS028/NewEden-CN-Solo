# coding: utf-8
"""UI adapters for the isolated Eden Build 3662168 client. No targeting or weapon calls."""
import blue
import log
import uthread
from carbonui import uiconst
from carbonui.primitives.container import Container
from carbonui.primitives.fill import Fill
from eve.client.script.ui.control.eveLabel import EveLabelMedium


def _button(parent, name, align, left, top, width, height, callback):
    body = Container(parent=parent, name=name, align=align, left=left, top=top, width=width, height=height,
                     idx=0, state=uiconst.UI_NORMAL)
    body.surface = Fill(bgParent=body, color=(0.12, 0.15, 0.19, 0.98), state=uiconst.UI_DISABLED)
    body.caption = EveLabelMedium(parent=body, align=uiconst.CENTER, idx=0, state=uiconst.UI_DISABLED)
    body.OnClick = callback
    return body


class FireSwitch(object):
    def __init__(self, parent):
        self.busy = False
        self.owner = None
        self.value = None
        # Under the left bank of controls, outside the 185px centre disc and the three module rows.
        self.button = _button(parent, 'edenAutoFire', uiconst.CENTERBOTTOM, -160, 3, 112, 24, self.click)
        self._paint(None)
        uthread.new(self._watch)

    def _identity(self):
        return session.charid, session.shipid

    def _paint(self, value):
        self.value = value
        if value is True:
            text, color = u'开', (0.015, 0.47, 0.23, 0.98)
        elif value is False:
            text, color = u'关', (0.18, 0.21, 0.25, 0.98)
        else:
            text, color = u'同步中', (0.56, 0.31, 0.035, 0.98)
        self.button.surface.SetRGBA(*color)
        self.button.caption.text = u'自动集火  ' + text
        self.button.hint = (u'自动集火  ' + text + u'<br>点击切换，仅使用炮台和定向导弹，不自动锁定。'
                            u'<br>服从舰船安全保护，高安绿灯不会自动攻击玩家。'
                            u'<br>手动停火后，解除全部锁定再锁定可恢复。')

    def _watch(self):
        while not self.button.destroyed:
            self.sync()
            blue.pyos.synchro.SleepWallclock(2500)

    def click(self, *args):
        if not self.busy and not self.button.destroyed:
            if self.owner != self._identity() or self.value is None:
                self.sync()
            else:
                self.sync(not self.value)

    def sync(self, desired=None):
        if self.busy or self.button.destroyed:
            return
        self.busy = True
        try:
            who = self._identity()
            if who != self.owner or desired is not None:
                self._paint(None)
            if not all(who):
                return
            remote = sm.RemoteSvc('edenAutoFire')
            if desired is None:
                reply = remote.GetEnabled(who[0])
            else:
                reply = remote.SetEnabled(who[0], desired)
            if self.button.destroyed:
                return
            if who == self._identity() and type(reply) in (int, bool) and reply in (0, 1):
                self.owner = who
                if self.value is not bool(reply):
                    self._paint(bool(reply))
            else:
                self._paint(None)
        except Exception:
            if not self.button.destroyed:
                self._paint(None)
            if desired is not None:
                log.LogException('Eden HUD switch was not acknowledged')
        finally:
            self.busy = False


def mount(ship_ui):
    parent = ship_ui.hudContainer
    current = getattr(parent, 'edenSwitch', None)
    if not current or current.button.destroyed:
        parent.edenSwitch = FireSwitch(parent)


_dock_generation = 0
_last_dock = None


def _dock():
    station = session.stationid
    structure = session.structureid
    if station or (structure and structure != session.shipid):
        return session.charid, station, structure


def after_session():
    global _dock_generation, _last_dock
    dock = _dock()
    if dock == _last_dock:
        return
    _last_dock = dock
    _dock_generation += 1
    if dock:
        uthread.new(_restore_lobby, dock, _dock_generation)


def _restore_lobby(dock, generation):
    from eve.client.script.ui.shared import dockedUI
    from eve.client.script.ui.shared.dockedUI.lobbyWnd import LobbyWnd
    for delay in (700, 1200, 2400):
        blue.pyos.synchro.SleepWallclock(delay)
        if generation != _dock_generation or dock != _dock():
            return
        try:
            if sm.GetService('viewState').IsCurrentViewSecondary():
                continue
            wnd = LobbyWnd.GetIfOpen()
            if wnd is None or wnd.destroyed:
                dockedUI.OpenLobbyWnd()
                wnd = LobbyWnd.GetIfOpen()
            if wnd and not wnd.destroyed:
                if wnd.IsMinimized():
                    wnd.Maximize()
                if not wnd.display:
                    wnd.display = True
                return
        except Exception:
            log.LogException('Eden dock lobby not ready')


def _isk(n):
    return u'{:,.2f} ISK'.format(float(n))


class Journal(object):
    """Independent, read-only view. Request the same personal rows as accountsvc, without the overview chart."""
    def __init__(self, parent):
        self.parent = parent
        self.page = 0
        self.rows = []
        self.busy = False
        self.char = session.charid
        self.head = Container(parent=parent, align=uiconst.TOTOP, height=34, idx=0, state=uiconst.UI_PICKCHILDREN)
        self.toggle = _button(self.head, 'edenJournal', uiconst.CENTERRIGHT, 0, 0, 112, 24, self.open)
        self.toggle.caption.text = u'查看收支明细'
        self.balance = EveLabelMedium(parent=self.head, align=uiconst.CENTERLEFT, state=uiconst.UI_DISABLED)
        self.sheet = Container(parent=parent, align=uiconst.TOALL, idx=1, state=uiconst.UI_HIDDEN)
        Fill(bgParent=self.sheet, color=(0.035, 0.055, 0.075, 1), state=uiconst.UI_DISABLED)
        self.body = Container(parent=self.sheet, align=uiconst.TOALL, idx=0, padding=12, state=uiconst.UI_PICKCHILDREN)
        self.refresh_balance()

    def refresh_balance(self):
        try:
            amount = sm.RemoteSvc('account').GetCashBalance(0)
            if not self.head.destroyed and self.char == session.charid:
                self.balance.text = u'星币余额    ' + _isk(amount)
        except Exception:
            if not self.head.destroyed:
                self.balance.text = u'余额暂时不可用'

    def open(self, *args):
        if self.busy or self.char != session.charid:
            return
        if self.sheet.display:
            if getattr(self.parent, '_edenNativeFailed', False):
                self.reload()
                return
            self.sheet.display = False
            self.toggle.caption.text = u'查看收支明细'
            return
        self.sheet.state = uiconst.UI_NORMAL
        self.sheet.display = True
        self.toggle.caption.text = u'刷新明细' if getattr(self.parent, '_edenNativeFailed', False) else u'返回原生视图'
        self.reload()

    def reload(self, *args):
        if self.busy or self.char != session.charid:
            return
        self.busy = True
        try:
            self.refresh_balance()
            from eve.common.lib import appConst
            account = sm.RemoteSvc('account')
            rows = account.GetTransactions(appConst.accountingKeyCash, None, None, False)
            if self.sheet.destroyed or self.char != session.charid:
                return
            self.rows = list(rows)
            self.page = 0
            self.show()
        except Exception:
            log.LogException('Eden journal read failed')
            if not self.sheet.destroyed:
                self.body.Flush()
                EveLabelMedium(parent=self.body, align=uiconst.TOTOP, text=u'收支明细读取失败，请关闭明细后重试。')
        finally:
            self.busy = False

    def show(self, *args):
        from carbonui.control.scrollContainer import ScrollContainer
        self.body.Flush()
        bar = Container(parent=self.body, align=uiconst.TOTOP, height=34, state=uiconst.UI_PICKCHILDREN)
        pages = max(1, (len(self.rows) + 39) // 40)
        self.page = max(0, min(self.page, pages - 1))
        def previous(*args):
            self.page -= 1
            self.show()
        def following(*args):
            self.page += 1
            self.show()
        for x, text, action in ((0, u'刷新', self.reload), (64, u'下一页', following), (128, u'上一页', previous)):
            _button(bar, 'journalAction', uiconst.CENTERRIGHT, x, 0, 60, 24, action).caption.text = text
        EveLabelMedium(parent=bar, align=uiconst.CENTERLEFT, text=u'近 30 天   %s / %s' % (self.page + 1, pages))
        area = ScrollContainer(parent=self.body, align=uiconst.TOALL)
        if not self.rows:
            EveLabelMedium(parent=area, align=uiconst.TOTOP, text=u'近 30 天没有交易记录')
        for row in self.rows[self.page * 40:self.page * 40 + 40]:
            try:
                name = u'交易类型 %s' % row.entryTypeID
                try:
                    kind = sm.GetService('account').GetRefTypeKeyByID(row.entryTypeID)
                    name = kind.entryTypeName or name
                except Exception:
                    pass
                import time
                date = time.strftime('%Y-%m-%d %H:%M', time.gmtime(row.transactionDate / 10000000.0 - 11644473600))
                color = 'ff76dfaf' if row.amount >= 0 else 'ffffac93'
                text = u'%s    %s    <color=0x%s>%s</color><br>余额    %s' % (
                    date, name, color, _isk(row.amount), _isk(row.balance))
            except Exception:
                text = u'该条记录格式异常'
            EveLabelMedium(parent=area, align=uiconst.TOTOP, padBottom=10, text=text)


def journal(panel, failed=False):
    if panel.destroyed:
        return
    current = getattr(panel, 'edenJournal', None)
    if current is None or current.head.destroyed:
        current = panel.edenJournal = Journal(panel)
    else:
        current.refresh_balance()
    if failed and not current.sheet.display:
        current.open()

def check_personal(parent):
    # AutoSelect queues a tasklet. A stale saved tab must not leave an empty wallet on first open.
    def check():
        blue.pyos.synchro.SleepWallclock(650)
        if parent.destroyed or not parent.display:
            return
        try:
            panel = parent.tabGroup.GetSelectedPanel()
            if panel is None:
                from eve.client.script.ui.shared.neocom.wallet import walletConst
                parent.tabGroup.SelectByID(walletConst.PANEL_PERSONALISK)
            elif (panel is parent.iskPanel and not panel.isInitialized and not getattr(panel, 'edenJournal', None)
                  and not getattr(panel, '_edenLoading', False)):
                panel.OnTabSelect()
        except Exception:
            log.LogException('Eden wallet selection recovery')
            journal(parent, True)
    uthread.new(check)
