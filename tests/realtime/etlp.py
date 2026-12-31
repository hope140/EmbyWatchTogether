"""Pipe the real ETLP controller to an in-memory mpv adapter."""
import json
import sys
from pathlib import Path
from contextlib import redirect_stdout

sys.path.insert(0, str(Path(sys.argv[1]).resolve()))
with redirect_stdout(sys.stderr):
    from tests.test_ewt_realtime_sync import FakeMpv
    from utils.ewt_realtime_sync import EwtRealtimeSyncClient

    sent = []
    mpv = FakeMpv(position=120, paused=True)
    now = 10.

    def load(**target):
        mpv.media_title = target['item_id'] + '.mkv'
        mpv.position = target['start_position_ms'] / 1000
        mpv.paused = target['is_paused']
        return target['media_source_id']

    c = EwtRealtimeSyncClient(device_id=sys.argv[2], item_id='ep1', media_source_id='ms1',
                              player=mpv, clock=lambda: now, switch_item_handler=load,
                              get_snapshot=mpv.snapshot, send_ws_message=lambda f, **kw: sent.append(f) or True)
    for line in sys.stdin:
        m = json.loads(line)
        if not mpv.paused and not mpv.buffering:
            mpv.position += (m['now'] / 1000 - now) * mpv.speed
        now = m['now'] / 1000
        if m['op'] == 'open':
            c.on_ws_connected(generation=1)
        if m['op'] == 'seek':
            mpv.position = m['position'] / 1000
        if m['op'] in ('play', 'pause'):
            mpv.paused = m['op'] == 'pause'
        if m['op'] in ('wait', 'recover'):
            mpv.buffering = m['op'] == 'wait'
        if m['op'] == 'select':
            for item in m['items']:
                mpv.media_title = item + '.mkv'
                mpv.position = 0
                c.on_item_changed(item, 'ms1', snapshot=mpv.snapshot())
        if m['op'] == 'stop':
            c.on_stop(generation=1)
        c.on_local_snapshot(mpv.snapshot())
        for f in m['frames']:
            c.offer_message(f['MessageType'], f['Data'], generation=1)
        c.pump()
        c.on_ws_tick(generation=1)
        print(json.dumps(dict(sent=sent, item=c.item_id, pos=round(mpv.position * 1000),
                              paused=mpv.paused)), file=sys.__stdout__, flush=True)
        sent.clear()
