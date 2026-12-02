import io
import json
import os
from pathlib import Path
import socket
import struct
import tempfile
import threading
import time
import unittest
from unittest import mock

import bridge


class BridgeTests(unittest.TestCase):
    def test_plan_reconstructs_encoder_and_decoder(self):
        kind, args = bridge.make_plan('-f rawvideo -pixel_format rgba -video_size 240x240 -framerate 10 -i pipe:0 -c:v libx264 -b:v 180k -f h264 pipe:1')
        self.assertEqual(kind, 'encode')
        self.assertIn('aud=1:repeat-headers=1:rc-lookahead=0', args)
        self.assertEqual(args[-1], 'pipe:1')
        kind, args = bridge.make_plan('-f h264 -r 10 -i pipe:0 -vf scale=240:240 -f rawvideo pipe:1')
        self.assertEqual(kind, 'decode')
        self.assertIn('262144', args)
        self.assertIn('-vsync', args)

    def test_camera_translates_to_v4l2(self):
        call = '-f dshow -video_size 640x480 -framerate 30 -i "video=/dev/video0" -vf "crop=min(iw\\,ih):min(iw\\,ih),scale=240:240:flags=bilinear,hflip" -f rawvideo pipe:1'
        kind, args = bridge.make_plan(call, lambda source: '/dev/video0')
        self.assertEqual(kind, 'capture')
        self.assertIn('video4linux2', args)
        self.assertNotIn('dshow', args)
        self.assertIn('/dev/video0', args)
        self.assertNotIn('fps=30', args)

    # Exact 0.5.0 plugin command lines (CaptureService.CaptureArguments, DecoderPipe).
    SELECT = r"""select='isnan(prev_selected_t)+gte(t-prev_selected_t\,0.0633)+lt(t\,prev_selected_t)',"""
    CROP = r"""crop=min(iw\,ih):min(iw\,ih),scale=240:240:flags=bilinear,hflip"""

    def plugin_capture(self, mode='', source='-f dshow ', device='-i "video=/dev/video0"', select=None):
        vf = (self.SELECT if select is None else select) + self.CROP
        return ('-hide_banner -loglevel error -nostdin -filter_threads 1 ' + source + mode + '-rtbufsize 8M ' + device +
                ' -an -vf "' + vf + '" -threads 1 -fps_mode passthrough -pix_fmt rgba -flush_packets 1 -f rawvideo pipe:1')

    def test_capture_decimation_survives_the_bridge(self):
        for mode in ('', '-video_size 640x480 -framerate 30 '):
            with self.subTest(mode=mode):
                kind, args = bridge.make_plan(self.plugin_capture(mode), lambda source: '/dev/video0')
                self.assertEqual(kind, 'capture')
                self.assertEqual(args[args.index('-vf') + 1], self.SELECT + self.CROP)
                self.assertEqual('-video_size' in args, bool(mode))
        synthetic = ('-hide_banner -loglevel error -nostdin -filter_threads 1 -re -f lavfi -i "testsrc2=size=320x240:rate=60" -an -vf "'
                     + self.SELECT + self.CROP + '" -threads 1 -fps_mode passthrough -pix_fmt rgba -flush_packets 1 -f rawvideo pipe:1')
        kind, args = bridge.make_plan(synthetic)
        self.assertEqual(args[args.index('-vf') + 1], self.SELECT + self.CROP)
        kind, args = bridge.make_plan(self.plugin_capture(select=''), lambda source: '/dev/video0')
        self.assertEqual(args[args.index('-vf') + 1], self.CROP, '0.4.x plugins without decimation still work')

    def test_decimation_is_validated(self):
        invalid = [
            self.SELECT.replace('0.0633', '0,0633'),
            self.SELECT.replace('0.0633', '5.0'),
            self.SELECT.replace('0.0633', '0.0001'),
            r"""select='eq(n\,0)',""",
            self.SELECT + r"""movie=/etc/passwd,""",
            self.SELECT.replace('+lt(t\\,prev_selected_t)', ''),
        ]
        for select in invalid:
            with self.subTest(select=select):
                with self.assertRaises(ValueError):
                    bridge.make_plan(self.plugin_capture(select=select), lambda source: '/dev/video0')

    def test_decoder_vflip_survives_the_bridge(self):
        plugin = ('-hide_banner -loglevel quiet -nostdin -threads 1 -flags low_delay -probesize 32 -analyzeduration 1 '
                  '-max_pixels 262144 -f h264 -r 10 -i pipe:0 -an -vf scale=240:240,vflip -filter_threads 1 -threads 1 '
                  '-fps_mode passthrough -pix_fmt rgba -flush_packets 1 -f rawvideo pipe:1')
        kind, args = bridge.make_plan(plugin)
        self.assertEqual(kind, 'decode')
        self.assertEqual(args[args.index('-vf') + 1], 'scale=240:240,vflip')
        self.assertEqual(args[args.index('-loglevel') + 1], 'error', 'the bridge keeps its own fixed log level')
        kind, args = bridge.make_plan(plugin.replace(',vflip', ''))
        self.assertEqual(args[args.index('-vf') + 1], 'scale=240:240')
        for vf in ('scale=240:240,hflip', 'scale=240:240,vflip,vflip', 'scale=240:240,vflip,movie=/etc/passwd'):
            with self.subTest(vf=vf):
                with self.assertRaises(ValueError):
                    bridge.make_plan(plugin.replace('scale=240:240,vflip', vf))

    def test_no_arbitrary_inputs_or_destinations(self):
        invalid = [
            '-f h264 -r 10 -i /etc/passwd -vf scale=240:240 -f rawvideo pipe:1',
            '-f h264 -r 10 -i pipe:0 -vf scale=4096:4096 -f rawvideo pipe:1',
            '-f h264 -r 10 -i pipe:0 -vf movie=/etc/passwd -f rawvideo pipe:1',
            '-f rawvideo -video_size 240x240 -framerate 10 -i pipe:0 -c:v libx264 -b:v 90000k -f h264 pipe:1',
            '-f lavfi -i movie=/tmp/foo -vf "crop=min(iw\\,ih):min(iw\\,ih),scale=240:240:flags=bilinear" -f rawvideo pipe:1',
        ]
        for args in invalid:
            with self.subTest(args=args):
                with self.assertRaises(ValueError):
                    bridge.make_plan(args)
        for device in ('video=/etc/passwd', 'video=http://localhost', 'video=/dev/v4l/by-id/../../etc/passwd'):
            with self.assertRaises((ValueError, FileNotFoundError)):
                bridge.camera_device(device)

    def test_catalog_is_nonopening_and_uses_stable_aliases(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sysfs, dev = root/'sys', root/'dev'
            (sysfs/'video0').mkdir(parents=True)
            (sysfs/'video0/name').write_text('USB Camera')
            dev.mkdir()
            (dev/'video0').touch()
            self.assertEqual(bridge.devices(sysfs, dev)[0][0], 'USB Camera (video0)')

    def test_authentication_and_framing(self):
        with bridge.MediaServer(__file__, token='a'*64) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                with socket.create_connection(server.server_address, timeout=3) as connection:
                    bridge.write_json(connection, {'protocol': 1, 'token': 'b'*64, 'command': 'ping'})
                    self.assertFalse(bridge.read_json(connection)['ok'])
                with socket.create_connection(server.server_address, timeout=3) as connection:
                    bridge.write_json(connection, {'protocol': 1, 'token': 'a'*64, 'command': 'ping'})
                    self.assertTrue(bridge.read_json(connection)['ok'])
                with socket.create_connection(server.server_address, timeout=3) as connection:
                    bridge.write_json(connection, {'protocol': 1, 'token': 'a'*64, 'command': 'start', 'args': 'run arbitrary command'})
                    self.assertFalse(bridge.read_json(connection)['ok'])
                with mock.patch.object(bridge, 'catalog_text', return_value=b'[linux] "Camera" (video)\n'):
                    with socket.create_connection(server.server_address, timeout=3) as connection:
                        bridge.write_json(connection, {'protocol': 1, 'token': 'a'*64, 'command': 'start', 'args': '-hide_banner -list_devices true -f dshow -i dummy'})
                        ready = bridge.read_json(connection)
                        self.assertTrue(ready['ok'])
                        self.assertEqual(ready['pid'], 0)
                        header = bridge.exact(connection, 5)
                        self.assertEqual(header[0], 2)
                        bridge.exact(connection, struct.unpack('<I', header[1:])[0])
                        header = bridge.exact(connection, 5)
                        self.assertEqual(header[0], 3)
                        self.assertEqual(struct.unpack('<i', bridge.exact(connection, 4))[0], 0)
            finally:
                server.shutdown()
                server.stop_all()
                thread.join(3)


if __name__ == '__main__':
    unittest.main(verbosity=2)
