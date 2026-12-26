"""Small MCP stdio CLI probe for live K1 verification against an opted-in Koikatsu session."""
from __future__ import annotations

import argparse
import asyncio
import base64
import json
from pathlib import Path
import sys
import time

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

HERE = Path(__file__).resolve().parent


async def run_cmd(args):
    params = StdioServerParameters(command=sys.executable, args=['-B', str(HERE / 'server.py')])
    async with stdio_client(params) as (read, write), ClientSession(read, write) as client:
        await client.initialize()

        if args.cmd == 'wait-bridge':
            deadline = time.monotonic() + args.timeout
            while True:
                r = await client.call_tool('maker_status', {})
                if not r.isError:
                    data = json.loads(r.content[0].text)
                    if data.get('connected'):
                        print(json.dumps(data, ensure_ascii=False, indent=2))
                        return 0
                else:
                    data = {'connected': False, 'error': r.content[0].text}
                if time.monotonic() > deadline:
                    print(json.dumps(data, ensure_ascii=False, indent=2))
                    return 2
                await asyncio.sleep(1.0)

        if args.cmd == 'status':
            r = await client.call_tool('maker_status', {})
            print('isError:', r.isError)
            print(r.content[0].text)
            return 1 if r.isError else 0

        if args.cmd == 'state':
            payload = {}
            if args.handle:
                payload['character_handle'] = args.handle
            r = await client.call_tool('character_state', payload)
            print('isError:', r.isError)
            print(r.content[0].text)
            return 1 if r.isError else 0

        if args.cmd == 'render':
            payload = {'character_handle': args.handle, 'view': args.view, 'yaw': args.yaw, 'size': args.size}
            if args.revision:
                payload['revision'] = args.revision
            r = await client.call_tool('render_preview', payload)
            print('isError:', r.isError)
            if r.isError:
                print(r.content[0].text)
                return 1
            print(r.content[0].text)
            png_b64 = next(c.data for c in r.content if c.type == 'image')
            png_bytes = base64.b64decode(png_b64)
            out = Path(args.out)
            out.parent.mkdir(parents=True, exist_ok=True)
            out.write_bytes(png_bytes)
            print('Saved PNG:', out, f'({len(png_bytes)} bytes)')
            return 0


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest='cmd', required=True)

    w = sub.add_parser('wait-bridge')
    w.add_argument('--timeout', type=float, default=90.0)

    sub.add_parser('status')

    st = sub.add_parser('state')
    st.add_argument('--handle', default=None)

    rn = sub.add_parser('render')
    rn.add_argument('--handle', required=True)
    rn.add_argument('--revision', default=None)
    rn.add_argument('--view', choices=['face', 'body'], default='face')
    rn.add_argument('--yaw', type=float, default=0.0)
    rn.add_argument('--size', type=int, default=512)
    rn.add_argument('--out', default='preview.png')

    args = p.parse_args()
    sys.exit(asyncio.run(run_cmd(args)))


if __name__ == '__main__':
    main()
