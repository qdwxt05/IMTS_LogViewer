"""Portable display preferences: versioned JSON, no log data or machine paths."""
from __future__ import annotations

from datetime import datetime
import json
import os
from pathlib import Path
import re
from tempfile import NamedTemporaryFile

CURRENT_NAME = 'IMTS_显示配置.json'
BACKUP_PREFIX = 'IMTS_配置备份_'
SCHEMA = 1


class ConfigError(ValueError):
    pass


def require(condition, section):
    if not condition:
        raise ConfigError(f'配置格式无效：{section}')


def valid_list(items, size, predicate):
    return type(items) is list and len(items) == size and all(predicate(v) for v in items)


def integer(value, lo, hi=None):
    return type(value) is int and value >= lo and (hi is None or value <= hi)


def boolean(value):
    return type(value) is bool


def validate(state, *, kinds, objects, pdo_count, panel_keys, channels_for):
    """Reject malformed backups before changing the running UI or current file."""
    require(isinstance(state, dict), '显示设置')
    require(valid_list(state.get('pdo'), pdo_count, boolean), 'PDO 勾选')
    require(all(boolean(state.get(k)) for k in ('custom', 'split', 'picker_open')), '显示开关')
    require(state.get('kind') in kinds, '信号类别')
    selectors = state.get('objects')
    require(isinstance(selectors, dict) and selectors.keys() == objects.keys()
            and all(v in objects[k] for k, v in selectors.items()), '设备编号')
    require(valid_list(state.get('tabs'), 3, lambda v: integer(v, 0, 1)), '显示标签页')
    if 'inspection_open' in state:
        require(boolean(state['inspection_open']), '分类标签页')
    event = state.get('event_layout')
    if 'event_layout' in state:
        require(isinstance(event, dict) and event.get('dock') in ('bottom', 'right')
                and boolean(event.get('collapsed')) and integer(event.get('width'), 50, 8192), '跳变布局')
    require(valid_list(state.get('sashes'), 2, lambda v: v is None or integer(v, 0, 2**31-1)), '分隔条位置')

    extras = state.get('extras')
    require(isinstance(extras, list), '设备信号勾选')
    seen_objects = set()
    for entry in extras:
        require(isinstance(entry, dict), '设备信号勾选')
        kind, ident = entry.get('kind'), entry.get('object')
        require(kind in kinds, '设备信号类别')
        require(ident in objects.get(kind, (None,)), '设备信号编号')
        require((kind, ident) not in seen_objects, '设备信号重复')
        seen_objects.add((kind, ident))
        keys = {c.key for c in channels_for(kind, ident)}
        selected = entry.get('checked')
        require(isinstance(selected, list) and all(isinstance(k, str) and k in keys for k in selected)
                and len(selected) == len(set(selected)), '设备信号勾选')

    panels = state.get('panels')
    require(isinstance(panels, list) and panels, '自定义分图')
    ids = set()
    for panel in panels:
        require(isinstance(panel, dict), '自定义分图')
        ident, name = panel.get('id'), panel.get('name')
        require(integer(ident, 1) and ident not in ids, '分图编号')
        ids.add(ident)
        require(isinstance(name, str) and name.strip() and '\x00' not in name, '分图名称')
        require(boolean(panel.get('shown')) and boolean(panel.get('expanded')), '分图显隐')
        series = panel.get('channels')
        require(isinstance(series, list), '分图曲线')
        seen_keys = set()
        for channel in series:
            require(isinstance(channel, dict), '分图曲线')
            k, ink = channel.get('key'), channel.get('color')
            require(isinstance(k, str) and k in panel_keys and k not in seen_keys, '分图变量')
            seen_keys.add(k)
            require(isinstance(ink, str) and re.fullmatch(r'#[\da-fA-F]{6}', ink, re.ASCII), '曲线颜色')
            require(boolean(channel.get('shown')), '曲线显隐')
    active = state.get('active_panel')
    require(integer(active, 1) and active in ids, '选中分图')
    require(integer(state.get('page_size'), 1, 12), '单页图数')
    return state


class ConfigStore:
    def __init__(self, directory: Path):
        self.directory = Path(directory)
        self.current = self.directory / CURRENT_NAME

    def read(self, path: Path | None = None):
        try:
            with (path if path is not None else self.current).open(encoding='utf-8-sig') as stream:
                payload = json.load(stream)
        except (ValueError, RecursionError) as exc:
            raise ConfigError('配置不是有效的 JSON 文件。') from exc
        require(isinstance(payload, dict) and type(payload.get('schema')) is int
                and payload['schema'] == SCHEMA, '不支持的配置版本')
        return payload.get('display')

    @staticmethod
    def encode(state):
        return (json.dumps({'schema': SCHEMA, 'display': state}, ensure_ascii=False, indent=2) + '\n').encode('utf-8')

    def save(self, state):
        data = self.encode(state)
        temp = None
        try:
            with NamedTemporaryFile(mode='wb', dir=self.directory, prefix='.imts-display-', suffix='.tmp',
                                    delete=False) as stream:
                temp = Path(stream.name)
                stream.write(data)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temp, self.current)
        finally:
            if temp is not None:
                temp.unlink(missing_ok=True)

    def backup(self, state):
        data = self.encode(state)
        stem = BACKUP_PREFIX + datetime.now().strftime('%Y%m%d_%H%M%S')
        i = 0
        while True:
            suffix = f'_{i:02d}' if i else ''
            target = self.directory / (stem + suffix + '.json')
            try:
                stream = target.open('xb')
            except FileExistsError:
                i += 1
                continue
            try:
                with stream:
                    stream.write(data)
                    stream.flush()
                    os.fsync(stream.fileno())
            except OSError:
                target.unlink(missing_ok=True)
                raise
            return target
