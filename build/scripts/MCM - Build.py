import argparse
import ast
import copy
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zlib
from collections import Counter
from pathlib import Path

LAYO = 0x025C95B6
XML = 0x0333406C
S3SA = 0x073FAA07
STBL = 0x220557DA

MCM_DECLARATION_GROUP = 0x004D434D

LOCALES = ("en-US", "zh-CN", "zh-TW", "cs-CZ", "da-DK", "nl-NL", "fi-FI", "fr-FR", "de-DE",
           "el-GR", "hu-HU", "it-IT", "ja-JP", "ko-KR", "no-NO", "pl-PL", "pt-PT", "pt-BR",
           "ru-RU", "es-ES", "es-MX", "sv-SE", "th-TH")

def fnv64(text):
    value = 0xCBF29CE484222325
    for byte in text.lower().encode("ascii"):
        value = ((value * 0x100000001B3) & 0xFFFFFFFFFFFFFFFF) ^ byte
    return value

def describe_key(key):
    return "%08X:%08X:%016X" % key

HEADER_SIZE = 96

def write_package(path, resources):
    items = sorted(resources, key=lambda pair: pair[0])
    if len({key for key, _ in items}) != len(items):
        raise ValueError("duplicate resource key")
    output = bytearray(HEADER_SIZE)
    index = bytearray(4)  # No shared fields.
    for (kind, group, instance), data in items:
        size = len(data)
        index += struct.pack("<IIIIIIIHH", kind, group, instance >> 32, instance & 0xFFFFFFFF,
                             len(output), 0x80000000 | size, size, 0, 1)
        output += data
    struct.pack_into("<4sII", output, 0, b"DBPF", 2, 0)
    struct.pack_into("<III", output, 0x24, len(items), 0, len(index))
    struct.pack_into("<II", output, 0x3C, 3, len(output))
    output += index
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    temp = Path(str(path) + ".tmp")
    temp.write_bytes(output)
    temp.replace(path)

def read_index(stream):
    header = stream.read(HEADER_SIZE)
    if header[:12] != struct.pack("<4sII", b"DBPF", 2, 0):
        raise ValueError(f"{stream.name}: not a TS3 DBPF 2.0 package")
    count, _, size = struct.unpack_from("<III", header, 0x24)
    version, offset = struct.unpack_from("<II", header, 0x3C)
    if version != 3:
        raise ValueError(f"{stream.name}: unsupported index version {version}")
    stream.seek(offset)
    index = stream.read(size)
    flags, = struct.unpack_from("<I", index)
    # DBPF can store type, group and the upper instance bits once for all rows.
    shared = [field for field in range(3) if flags & (1 << field)]
    constants = struct.unpack_from(f"<{len(shared)}I", index, 4)
    row = struct.Struct(f"<{8 - len(shared)}I")
    cursor = 4 + 4 * len(shared)
    if cursor + count * row.size > len(index):
        raise ValueError(f"{stream.name}: incomplete package index")
    for _ in range(count):
        fields = list(row.unpack_from(index, cursor))
        cursor += row.size
        for field, value in zip(shared, constants):
            fields.insert(field, value)
        kind, group, high, low, start, packed, expanded, compression = fields
        yield (kind, group, high << 32 | low), start, packed & 0x7FFFFFFF, expanded, compression & 0xFFFF

# Expands a RefPack-compressed package resource.
def refpack_decode(data, expected):
    if len(data) < 2 or data[1] != 0xFB:
        raise ValueError("not RefPack")
    width = 4 if data[0] & 0x80 else 3
    position = 2 + (width if data[0] & 1 else 0) + width
    output = bytearray()
    while position < len(data):
        command = data[position]
        position += 1
        if command >= 0xFC:
            output += data[position:position + (command & 3)]
            break
        if command >= 0xE0:
            plain_count, distance, copy_count = ((command & 31) << 2) + 4, 0, 0
        elif command >= 0xC0:
            first_byte, second_byte, third_byte = data[position:position + 3]
            position += 3
            plain_count, distance, copy_count = command & 3, ((command & 16) << 12) + (first_byte << 8) + second_byte + 1, ((command & 12) << 6) + third_byte + 5
        elif command >= 0x80:
            first_byte, second_byte = data[position:position + 2]
            position += 2
            plain_count, distance, copy_count = first_byte >> 6, ((first_byte & 63) << 8) + second_byte + 1, (command & 63) + 4
        else:
            first_byte = data[position]
            position += 1
            plain_count, distance, copy_count = command & 3, ((command & 96) << 3) + first_byte + 1, ((command & 28) >> 2) + 3
        output += data[position:position + plain_count]
        position += plain_count
        if copy_count:
            if distance > len(output) or len(output) + copy_count > expected:
                raise ValueError("invalid RefPack copy")
            # Overlapping copies repeat their initial span.
            start = len(output) - distance
            span = output[start:start + min(distance, copy_count)]
            output.extend((span * ((copy_count + distance - 1) // distance))[:copy_count])
    if len(output) != expected:
        raise ValueError("RefPack size mismatch")
    return bytes(output)

def read_resources(path, wanted=None, game_keys=None):
    """Collect collision keys during the same scan that reads selected payloads."""
    with Path(path).open("rb") as stream:
        for key, start, packed, expanded, compression in read_index(stream):
            if game_keys is not None:
                game_keys.add(key)
            if wanted is not None and not wanted(key):
                continue
            stream.seek(start)
            data = stream.read(packed)
            if len(data) != packed:
                raise ValueError(f"{path}: truncated resource {describe_key(key)}")
            if compression == 0xFFFF:
                data = refpack_decode(data, expanded)
            elif compression == 0x5A42:
                data = zlib.decompress(data)
            elif compression:
                raise ValueError(f"unsupported compression {compression:#x}")
            yield key, data

STBL_HEADER = struct.Struct("<4sB2xI6x")
STBL_ENTRY = struct.Struct("<QI")

def stbl_key(locale, family):
    return (STBL, 0, (LOCALES.index(locale) << 56) | (fnv64(family) & 0x00FFFFFFFFFFFFFF))

def encode_stbl(strings):
    output = bytearray(STBL_HEADER.pack(b"STBL", 2, len(strings)))
    for string_id, text in sorted((fnv64(name), text) for name, text in strings.items()):
        raw = text.encode("utf-16le")
        output += STBL_ENTRY.pack(string_id, len(raw) // 2) + raw
    return bytes(output)

def wrap_s3sa(assembly):
    blocks = (len(assembly) + 511) // 512
    if blocks > 0xFFFF:
        raise ValueError("assembly too large for S3SA")
    header = struct.pack("<BI64sH", 1, 0x2BC4F79F, bytes(64), blocks)
    return header + bytes(8 * blocks) + assembly.ljust(512 * blocks, b"\0")

# Returns the .NET assembly stored inside an S3SA resource.
def unwrap_s3sa(resource):
    position = 1
    if resource[0] >= 2:
        length = struct.unpack_from("<I", resource, position)[0]
        position += 4 + 2 * length
    position += 4 + 64
    blocks = struct.unpack_from("<H", resource, position)[0]
    position += 2
    table = resource[position:position + 8 * blocks]
    position += 8 * blocks
    if len(table) != 8 * blocks:
        raise ValueError("truncated assembly block table")
    if not any(table):
        return resource[position:position + blocks * 512]
    entries = struct.unpack("<%dQ" % blocks, table)
    size = len(table)
    seed = sum(entries) & (size - 1)
    output = bytearray()
    for entry in entries:
        if entry & 1:
            output += bytes(512)
            continue
        chunk = resource[position:position + 512]
        position += 512
        for byte in chunk:
            output.append(byte ^ table[seed])
            seed = (seed + byte) % size
    return bytes(output)

def assembly_details(data):
    if data[:2] != b"MZ":
        raise ValueError("not a PE file")
    header_start = struct.unpack_from("<I", data, 60)[0]
    if data[header_start:header_start + 4] != b"PE\0\0":
        raise ValueError("missing PE signature")
    machine = struct.unpack_from("<H", data, header_start + 4)[0]
    magic = struct.unpack_from("<H", data, header_start + 24)[0]
    meta = data.index(b"BSJB")
    length = struct.unpack_from("<I", data, meta + 12)[0]
    runtime = data[meta + 16:meta + 16 + length].rstrip(b"\0").decode("ascii")
    return {"machine": machine, "pe32": magic == 0x10B, "runtime": runtime}

ORIGINAL_WINDOW = "OptionsDialog"
ORIGINAL_WINDOW_ID = fnv64(ORIGINAL_WINDOW)

TEMPLATES = {
    "dialog": ("Dialog", "root"),
    "shell": ("Sims3CustomDialog", "first"),
    "title": ("Text", None, "51,17,588,44"),
    "header": ("Text", None, "14,-243,572,-221"),
    "rule": ("Window", None, "12,-221,575,-218"),
    "checkbox": ("Button", 0xA83F6217),
    "slider": ("Slider", 0xA83F6226),
    "slider_value": ("Text", 0xA83F6227),
    "combo": ("Sims3ComboBox", 0xA83F6211),
    "field": ("Window", None, "0,53,57,81"),
    "textedit": ("TextEdit", 0xA83F627A),
    "push": ("Sims3IconButton", 0xA83F6212),
    "body": ("Text", 0xA83F6218),
    "grid": ("ItemGrid", 0xA83F6299),
    "ok": ("Sims3IconButton", 0xA83F6208),
    "cancel": ("Sims3IconButton", 0xA83F6209),
    "page": ("Window", 0xA83F6210),

}

EXTRA_TEMPLATES = {
    "journal": (0x57560E847AC1F2F1, ("Dialog", "root")),
    "sort": (0xE49587E62514842A, ("Button", 0x0CC8D130)),
    "icon": (0x93104C7EA350E1E1, ("Window", 0x05AC1606)),
}

BASE = 0x4D434D00
IDS = {
    "Frame": BASE + 0x01, "Title": BASE + 0x02, "SearchField": BASE + 0x03, "Search": BASE + 0x04,
    "ModList": BASE + 0x05, "ModTitle": BASE + 0x06, "TabStrip": BASE + 0x07, "TabPrev": BASE + 0x08,
    "TabNext": BASE + 0x09, "Settings": BASE + 0x0A, "Status": BASE + 0x0B, "Restore": BASE + 0x0C,
    "Accept": BASE + 0x0D, "Cancel": BASE + 0x0E, "SearchHint": BASE + 0x0F,
    "ModInfo": BASE + 0x11, "PageBack": BASE + 0x12, "PageTitle": BASE + 0x13, "Upper": BASE + 0x14,
    "Shell": BASE + 0x1A, "ContentPanel": BASE + 0x15, "ListBack": BASE + 0x16, "Lower": BASE + 0x17, "Corner": BASE + 0x1B, "ListEmpty": BASE + 0x19, "RowNote": BASE + 0x2A,
    "Row": BASE + 0x20, "RowLabel": BASE + 0x21, "RowCheck": BASE + 0x22, "RowSlider": BASE + 0x23,
    "RowValue": BASE + 0x24, "RowCombo": BASE + 0x25, "RowField": BASE + 0x26, "RowEdit": BASE + 0x27,
    "RowButton": BASE + 0x28, "RowRule": BASE + 0x29, "Tab": BASE + 0x30, "Sort": BASE + 0x18,
    "RowPending": BASE + 0x2B, "ModIcon": BASE + 0x1C, "ModVersion": BASE + 0x1D, "RowMark": BASE + 0x2C,
}
LAYOUTS = {name: f"ModConfigurationMenu_{name}_r1" for name in (
    "Dialog", "ModCell", "Tab", "TabSelected", "RowToggle", "RowSlider", "RowChoice",
    "RowText", "RowAction", "RowHeader", "RowLabel", "RowRule", "RowLink", "RowListItem", "RowListAdd",
)}
DIALOG_WIDTH, DIALOG_HEIGHT = 1100, 620
MOD_ROW_WIDTH, MOD_ROW_HEIGHT = 240, 28
LIST_LEFT = 22
LIST_RIGHT = LIST_LEFT + 8 + MOD_ROW_WIDTH + 8
FRAME_LEFT, FRAME_RIGHT = 2, DIALOG_WIDTH - 15
OUTLINE_LEFT, OUTLINE_RIGHT = 4, 6
PANEL_LEFT = LIST_RIGHT + 24
PANEL_RIGHT = FRAME_RIGHT - (LIST_LEFT + OUTLINE_LEFT - FRAME_LEFT) + OUTLINE_RIGHT
PANEL_TOP, PANEL_BOTTOM = 104, 524
GRID_INSET = 10
GRID_PADDING, SCROLLBAR_WIDTH = 1 + 6, 19
ROW_WIDTH, ROW_HEIGHT = PANEL_RIGHT - PANEL_LEFT - 2 * GRID_INSET - GRID_PADDING - SCROLLBAR_WIDTH, 32
SETTINGS_ROWS = 11
MOD_ROWS = 14
SMALL_FONT = "0x062eae02"
TAB_HEIGHT, TAB_OVERLAP, BAR_HEIGHT = 30, 4, 30
REVIEW_BUTTON_WIDTH = 64

def find_property(control_node, name):
    return control_node.find("prop[@name='%s']" % name)

def property_value(control_node, name):
    field = find_property(control_node, name)
    return None if field is None else field.get("value")

def find_control(root, selector):
    control_type = selector[0]
    if selector[1] == "root":
        found = [child for child in root.findall("object") if child.get("cls") == control_type]
    elif selector[1] == "first":
        found = [child for child in root.iter("object") if child.get("cls") == control_type][:1]
    elif selector[1] is not None:
        found = [child for child in root.iter("object") if child.get("cls") == control_type
                 and property_value(child, "ControlID") is not None and int(property_value(child, "ControlID"), 16) == selector[1]]
    else:
        found = [child for child in root.iter("object") if child.get("cls") == control_type and property_value(child, "Area") == selector[2]]
    if len(found) != 1:
        raise ValueError("native template %r matched %d controls" % (selector, len(found)))
    return found[0]

def load_templates(ui_package, game_keys):
    instances = {ORIGINAL_WINDOW_ID} | {instance for instance, _ in EXTRA_TEMPLATES.values()}
    wanted = {(LAYO, 0, instance) for instance in instances}
    roots = {key[2]: ET.fromstring(data) for key, data in
             read_resources(ui_package, wanted.__contains__, game_keys)}
    missing = instances - roots.keys()
    if missing:
        raise ValueError(f"native layout {min(missing):016X} not found in {ui_package}")
    found = {name: find_control(roots[ORIGINAL_WINDOW_ID], selector) for name, selector in TEMPLATES.items()}
    for name, (instance, selector) in EXTRA_TEMPLATES.items():
        found[name] = find_control(roots[instance], selector)
    return found

def copy_control(control_node, keep_children=False):
    control_node = copy.deepcopy(control_node)
    flags = find_property(control_node, "WindowFlags")
    if flags is not None and not keep_children:
        flags.set("value", "0x%08x" % (int(flags.get("value"), 16) | 0x1))
    if not keep_children:
        children = find_property(control_node, "Children")
        if children is not None:
            control_node.remove(children)
    for field in control_node.iter("prop"):
        if not keep_children and field.get("name") == "Anchor":
            field.set("value", "5")
        if field.get("type") == "string" and "count" in field.attrib:
            for value in field.findall("value"):
                field.remove(value)
            field.set("count", "0")
    for child in control_node.iter("object"):
        for field in child.findall("prop"):
            name = field.get("name")
            if name in ("Comment", "TooltipText"):
                child.remove(field)
            elif field.get("type") == "string":
                field.attrib.pop("key", None)
                if name == "Caption":
                    field.set("value", "")
    return control_node

def set_value(control_node, name, value):
    field = find_property(control_node, name)
    if field is None:
        raise ValueError("%s has no %s" % (control_node.get("cls"), name))
    field.set("value", value)

def place_control(control_node, control_id, area):
    set_value(control_node, "ControlID", f"0x{control_id:08x}")
    set_value(control_node, "Area", "%g,%g,%g,%g" % area)
    return control_node

def add_children(parent, children):
    child_list = find_property(parent, "Children")
    if child_list is None:
        child_list = ET.SubElement(parent, "prop", {"name": "Children", "propid": "0xeec1b00b", "type": "object"})
    child_list.extend(children)
    child_list.set("count", str(len(child_list.findall("object"))))
    return parent

def clear_child_ids(control_node):
    for child in control_node.iter("object"):
        if find_property(child, "ControlID") is not None and child is not control_node:
            set_value(child, "ControlID", "0")

def plain_window(controls, control_id, area):
    window = copy_control(controls["rule"])
    fill = find_property(window, "FillDrawable")
    if fill is not None:
        window.remove(fill)
    set_value(window, "ShadeColor", "0xffffffff")
    return place_control(window, control_id, area)

def make_layout(root_object):
    layout = ET.Element("graph", {"class": "Layout", "type": "Layout"})
    layout.append(root_object)
    return layout

def layout_bytes(layout):
    ET.indent(layout, space="  ")
    body = ET.tostring(layout, encoding="unicode")
    return ('<?xml version="1.0" encoding="utf-8"?>\n' + body + "\n").encode("utf-8")

def ignore_mouse(control_node):
    set_value(control_node, "WindowFlags", "0x%08x" % (int(property_value(control_node, "WindowFlags"), 16) | 0x10))
    return control_node

def label(controls, area, control_id=None, single_line=False):
    text = ignore_mouse(copy_control(controls["header"]))
    set_value(text, "TextFont", property_value(controls["checkbox"], "TextFont"))
    set_value(text, "HorizontalAlign", "4")
    set_value(text, "VerticalAlign", "2")
    if single_line:
        set_value(text, "WordWrap", "0")
        set_value(text, "Overflow", "2")
    return place_control(text, control_id if control_id else IDS["RowLabel"], area)

def text_box(controls, control_id, area):
    edit = place_control(copy_control(controls["textedit"]), control_id, area)
    set_value(edit, "HorizontalAlign", "0")
    return edit

def build_layouts(controls):
    output = {}

    def control(template, name, area):
        control_node = copy_control(controls[template])
        if template in ("header", "title", "icon", "body"):
            ignore_mouse(control_node)
        return place_control(control_node, IDS[name], area)

    def grid(name, area, width, height, rows):
        control_node = control("grid", name, area)
        set_value(control_node, "CellArea", f"{width},{height}")
        set_value(control_node, "VisibleRows", str(rows))
        set_value(control_node, "DefaultLayout", "")
        set_value(control_node, "DefaultCellCount", "0")
        set_value(control_node, "ForceCellTooltips", "False")
        set_value(control_node, "CellPadding", "0,0,0,0")
        return control_node

    window_width = DIALOG_WIDTH
    dialog = place_control(copy_control(controls["dialog"]), 0, (0, 0, window_width, DIALOG_HEIGHT))
    dialog.set("id", "0x00000001")
    frame = plain_window(controls, IDS["Frame"], (0, 0, window_width, DIALOG_HEIGHT))
    shell = copy_control(controls["shell"], keep_children=True)
    clear_child_ids(shell)
    buttons = find_property(shell, "Children").find("object")
    set_value(buttons, "ControlID", "0x%08x" % IDS["Shell"])
    for child in shell.iter("object"):
        if child.get("cls") == "Sims3IconButton":
            area = property_value(child, "Area")
            if area == property_value(controls["ok"], "Area"):
                set_value(child, "ControlID", "0x%08x" % IDS["Accept"])
            elif area == property_value(controls["cancel"], "Area"):
                set_value(child, "ControlID", "0x%08x" % IDS["Cancel"])
    surfaces = []
    for index, (name, bounds) in enumerate([
            ("Upper", (0, 0, window_width, 534)), ("Lower", (0, 534, window_width - 144, 620)), ("Corner", (window_width - 144, 534, window_width, 620))]):
        left, top, _, _ = bounds
        clip = plain_window(controls, BASE + 0x40 + index, bounds)
        set_value(clip, "WindowFlags", "0x00002413")
        face = plain_window(controls, IDS[name], (-left, -top, window_width - left, DIALOG_HEIGHT - top))
        set_value(face, "WindowFlags", "0x00002013")
        drawable = copy.deepcopy(find_property(shell if name == "Corner" else controls["journal"], "DialogDrawable"))
        drawable.set("name", "FillDrawable")
        face.append(drawable)
        add_children(clip, [face])
        surfaces.append(clip)
    title = control("title", "Title", (40, 17, window_width - 40, 44))

    search = text_box(controls, IDS["Search"], (LIST_LEFT + 9, 60, LIST_RIGHT - 49, 82))
    hint = label(controls, (LIST_LEFT + 13, 58, LIST_RIGHT - 53, 84), IDS["SearchHint"], single_line=True)
    field = control("field", "SearchField", (LIST_LEFT + 3, 56, LIST_RIGHT - 43, 86))
    sort = control("sort", "Sort", (LIST_RIGHT - 37, 55, LIST_RIGHT - 5, 87))
    empty_message = label(controls, (LIST_LEFT + 12, PANEL_TOP + 12, LIST_RIGHT - 12, PANEL_TOP + 44), IDS["ListEmpty"])
    set_value(empty_message, "HorizontalAlign", "1")
    set_value(empty_message, "WindowFlags", "0x%08x" % (int(property_value(empty_message, "WindowFlags"), 16) & ~0x1))
    grid_left = LIST_LEFT + 7
    grid_top = PANEL_TOP + 8
    mods = grid("ModList", (grid_left, grid_top, grid_left + MOD_ROW_WIDTH + GRID_PADDING + SCROLLBAR_WIDTH,
                            grid_top + MOD_ROWS * MOD_ROW_HEIGHT), MOD_ROW_WIDTH, MOD_ROW_HEIGHT, MOD_ROWS)
    list_background = control("page", "ListBack", (LIST_LEFT, PANEL_TOP, LIST_RIGHT, PANEL_BOTTOM))

    heading_left = PANEL_LEFT + 6
    icon = control("icon", "ModIcon", (heading_left, 52, heading_left + 44, 96))
    set_value(icon, "WindowFlags", "0x%08x" % (int(property_value(icon, "WindowFlags"), 16) & ~0x1))
    mod_name = control("title", "ModTitle", (heading_left, 50, PANEL_RIGHT - 4, 74))
    set_value(mod_name, "HorizontalAlign", "4")
    set_value(mod_name, "WordWrap", "0")
    set_value(mod_name, "Overflow", "2")
    version = label(controls, (heading_left, 54, PANEL_RIGHT - 4, 78), IDS["ModVersion"], single_line=True)
    set_value(version, "VerticalAlign", property_value(mod_name, "VerticalAlign"))
    mod_description = label(controls, (heading_left, 74, PANEL_RIGHT - 4, 100), IDS["ModInfo"])
    set_value(mod_description, "TextFont", SMALL_FONT)
    set_value(mod_description, "WordWrap", "4")
    set_value(mod_description, "Overflow", "2")
    tab_strip = plain_window(controls, IDS["TabStrip"], (PANEL_LEFT + OUTLINE_LEFT, PANEL_TOP, PANEL_RIGHT - 82, PANEL_TOP + TAB_HEIGHT - TAB_OVERLAP + OUTLINE_LEFT + 3))
    set_value(tab_strip, "WindowFlags", "0x%08x" % (int(property_value(tab_strip, "WindowFlags"), 16) | 0x400))
    previous_tab = control("push", "TabPrev", (PANEL_RIGHT - 78, PANEL_TOP, PANEL_RIGHT - 44, PANEL_TOP + BAR_HEIGHT))
    next_tab = control("push", "TabNext", (PANEL_RIGHT - 40, PANEL_TOP, PANEL_RIGHT - OUTLINE_RIGHT, PANEL_TOP + BAR_HEIGHT))
    back = control("push", "PageBack", (PANEL_LEFT + OUTLINE_LEFT, PANEL_TOP, PANEL_LEFT + 124, PANEL_TOP + BAR_HEIGHT))
    page_title = control("header", "PageTitle", (PANEL_LEFT + 134, PANEL_TOP, PANEL_RIGHT - OUTLINE_RIGHT, PANEL_TOP + BAR_HEIGHT))
    content_top = PANEL_TOP + TAB_HEIGHT - TAB_OVERLAP
    settings_top = content_top + 12
    settings = grid("Settings", (PANEL_LEFT + GRID_INSET, settings_top, PANEL_RIGHT - GRID_INSET,
                                 settings_top + SETTINGS_ROWS * ROW_HEIGHT), ROW_WIDTH, ROW_HEIGHT, SETTINGS_ROWS)
    set_value(settings, "UseCellColors", "False")
    status = control("body", "Status", (PANEL_LEFT + 28, 260, PANEL_RIGHT - 28, 340))
    content = control("page", "ContentPanel", (PANEL_LEFT, content_top, PANEL_RIGHT, PANEL_BOTTOM))

    restore = control("push", "Restore", (LIST_LEFT + 4, PANEL_BOTTOM + 8, LIST_RIGHT - 1, PANEL_BOTTOM + 42))
    add_children(frame, [title, search, hint, field, sort, empty_message, mods, list_background,
                         status, settings, page_title, back, previous_tab, next_tab, tab_strip, mod_description, version,
                         mod_name, icon, content, restore, buttons] + surfaces)
    add_children(dialog, [frame])
    output["Dialog"] = make_layout(dialog)

    cell = ignore_mouse(plain_window(controls, IDS["Row"], (0, 0, MOD_ROW_WIDTH, MOD_ROW_HEIGHT)))
    cell.set("id", "0x00000001")
    # The native single-line font sits low in the 28-unit highlight. Keep the full click target.
    baseline = MOD_ROW_HEIGHT - 5
    add_children(cell, [label(controls, (10, 0, MOD_ROW_WIDTH - 22, baseline), single_line=True),
                        label(controls, (MOD_ROW_WIDTH - 20, 0, MOD_ROW_WIDTH - 6, baseline), IDS["RowMark"], single_line=True)])
    output["ModCell"] = make_layout(cell)

    tab = control("push", "Tab", (0, 0, 121, TAB_HEIGHT))
    set_value(tab, "ButtonType", "3")
    set_value(tab, "ButtonGroupID", "0x4d43")
    set_value(tab, "CaptionOffset", "0,0")
    tab.set("id", "0x00000001")
    output["Tab"] = make_layout(tab)
    output["TabSelected"] = make_layout(copy.deepcopy(tab))

    row_width, row_height = ROW_WIDTH, ROW_HEIGHT
    middle = row_width // 2 - 40
    end = row_width - REVIEW_BUTTON_WIDTH - 16

    def note(indent):
        text = label(controls, (indent, 16, row_width - 8, row_height), IDS["RowNote"])
        set_value(text, "TextFont", SMALL_FONT)
        set_value(text, "WordWrap", "4")
        set_value(text, "Overflow", "2")
        return text

    def row(name, *children):
        root = plain_window(controls, IDS["Row"], (0, 0, row_width, row_height))
        root.set("id", "0x00000001")
        output["Row" + name] = make_layout(add_children(root, children))

    def pending():
        return control("push", "RowPending", (row_width - REVIEW_BUTTON_WIDTH - 8, 4, row_width - 8, row_height - 4))

    # Row labels draw their text at the bottom of their area, so 23 keeps it level with the control beside it.
    def caption():
        return label(controls, (8, 0, middle - 8, 23))

    def button():
        return control("push", "RowButton", (end + 8, 0, row_width - 8, row_height))

    row("Toggle", pending(), control("checkbox", "RowCheck", (8, 2, end, row_height - 2)), note(36))
    row("Slider", pending(), caption(),
        control("slider", "RowSlider", (middle, 4, end - 96, 29)),
        control("slider_value", "RowValue", (end - 88, 8, end, 24)), note(8))
    row("Choice", pending(), caption(), control("combo", "RowCombo", (middle, 1, middle + 260, row_height - 1)), note(8))
    row("Text", pending(), text_box(controls, IDS["RowEdit"], (middle + 6, 6, middle + 254, 26)),
        caption(), control("field", "RowField", (middle, 2, middle + 260, row_height - 2)), note(8))
    row("Action", control("push", "RowButton", (8, 3, middle - 8, row_height - 3)), note(8))
    row("Header", control("header", "RowLabel", (8, 4, row_width - 8, 26)),
        control("rule", "RowRule", (8, 27, row_width - 8, 30)))
    row("Label", label(controls, (8, 0, row_width - 8, row_height)), note(8))
    row("Rule", control("rule", "RowRule", (8, 15, row_width - 8, 18)))
    row("Link", caption(), label(controls, (middle, 0, end, 23), IDS["RowValue"], single_line=True), button(), note(8))
    row("ListItem", label(controls, (24, 0, end, row_height), single_line=True), button())
    row("ListAdd", text_box(controls, IDS["RowEdit"], (26, 6, end - 6, 26)),
        control("field", "RowField", (20, 2, end, row_height - 2)), button())
    return output

def read_bounds(control_node):
    bounds = property_value(control_node, "Area")
    return tuple(float(coordinate) for coordinate in bounds.split(",")) if bounds else None

def fits_inside(inner, outer):
    return inner[0] >= outer[0] and inner[1] >= outer[1] and inner[2] <= outer[2] and inner[3] <= outer[3]

def check_draw_order(name, root):
    for parent in root.iter("object"):
        children = find_property(parent, "Children")
        if children is None:
            continue
        children = children.findall("object")
        for index, panel in enumerate(children):
            if find_property(panel, "FillDrawable") is None or panel.get("cls") != "Window":
                continue
            outer = read_bounds(panel)
            for later in children[index + 1:]:
                inner = read_bounds(later)
                if outer and inner and fits_inside(inner, outer):
                    raise ValueError("%s: background %s (%s) would cover %s (%s)" % (
                        name, property_value(panel, "ControlID"), property_value(panel, "Area"),
                        later.get("cls"), property_value(later, "Area")))

def generate(ui_package, game_keys=None):
    resources = []
    for key, layout in build_layouts(load_templates(ui_package, game_keys)).items():
        check_draw_order(LAYOUTS[key], layout)
        resources.append(((LAYO, 0, fnv64(LAYOUTS[key])), layout_bytes(layout)))
    return resources

ROOT = Path(__file__).resolve().parents[2]

MOD_NAME = "ModConfigurationMenu"
STARTUP_CLASS = "ModConfigurationMenu.Core.McmBootstrap"
TEXT_TABLE = "ModConfigurationMenu.Strings"
UI_PREFIX = "ModConfigurationMenu/UI:"

GAME_FILES = ["mscorlib.dll", "System.dll", "System.Xml.dll", "ScriptCore.dll", "SimIFace.dll", "UI.dll"]
GAME_SCRIPT_PACKAGES = ["simcore.package", "scripts.package", "gameplay.package"]
INSTANTIATOR = b'<?xml version="1.0" encoding="utf-8"?>\n<base>\n  <Current_Tuning>\n    <kInstantiator value="True" />\n  </Current_Tuning>\n</base>\n'

# Both reference discovery and PE normalization use the same CLR stream directory.
def read_assembly_sections(data):
    meta = data.index(b"BSJB")
    length = struct.unpack_from("<I", data, meta + 12)[0]
    position = meta + 16 + length + 2
    count = struct.unpack_from("<H", data, position)[0]
    position += 2
    streams = {}
    for _ in range(count):
        offset, size = struct.unpack_from("<II", data, position)
        position += 8
        end = data.index(b"\0", position)
        name = data[position:end].decode("ascii")
        position = (end + 4) & ~3
        streams[name] = (meta + offset, size)
    return streams

def assembly_name(data):
    streams = read_assembly_sections(data)
    tables = streams.get("#~") or streams["#-"]
    strings = streams["#Strings"][0]
    table_start = tables[0]
    heap_sizes = data[table_start + 6]
    valid = struct.unpack_from("<Q", data, table_start + 8)[0]
    rows = table_start + 24 + 4 * bin(valid).count("1")
    index = struct.unpack_from("<I" if heap_sizes & 1 else "<H", data, rows + 2)[0]
    end = data.index(b"\0", strings + index)
    return data[strings + index:end].decode("utf-8")

# Clears the PE timestamp and derives the module ID from the content, so identical source builds give identical bytes.
def make_build_repeatable(data):
    data = bytearray(data)
    header_start = struct.unpack_from("<I", data, 60)[0]
    struct.pack_into("<I", data, header_start + 8, 0)
    guid, size = read_assembly_sections(data).get("#GUID", (0, 0))
    if size >= 16:
        data[guid:guid + 16] = bytes(16)
        data[guid:guid + 16] = hashlib.sha256(data).digest()[:16]
    return bytes(data)

def find_game_folder(game_dir):
    root = Path(game_dir)
    for candidate in (root / "Game" / "Bin", root / "Bin", root):
        if (candidate / "gameplay.package").is_file():
            return candidate
    raise ValueError("Game/Bin with gameplay.package not found under " + str(game_dir))

def extract_game_files(game_folder, work_folder, game_keys):
    for package in GAME_SCRIPT_PACKAGES:
        scripts = read_resources(game_folder / package, lambda key: key[0] == S3SA, game_keys)
        for _, payload in scripts:
            dll = unwrap_s3sa(payload)
            name = assembly_name(dll)
            if name in GAME_FILES:
                (work_folder / name).write_bytes(dll)
    missing = [name for name in GAME_FILES if not (work_folder / name).is_file()]
    if missing:
        raise ValueError("missing game assemblies: " + ", ".join(missing))

def find_compiler(requested):
    candidates = [requested] if requested else []
    if os.name == "nt":
        windir = os.environ.get("WINDIR", r"C:\Windows")
        candidates.append(str(Path(windir) / "Microsoft.NET" / "Framework" / "v3.5" / "csc.exe"))
        for variable in ("ProgramFiles", "ProgramFiles(x86)"):
            folder = Path(os.environ.get(variable, "C:/Program Files"))
            candidates.extend(str(compiler_path) for compiler_path in sorted(folder.glob("Microsoft Visual Studio/*/*/MSBuild/Current/Bin/Roslyn/csc.exe"), reverse=True))
            candidates.append(str(folder / "Mono/bin/mcs.bat"))
    candidates.extend(("mcs", "csc"))
    for candidate in candidates:
        path = candidate if Path(candidate).is_file() else shutil.which(candidate)
        if path and "v4.0.30319" not in path:
            return path, "mcs" if Path(path).name.lower().startswith("mcs") else "csc"
    raise RuntimeError("No usable C# compiler. Install Mono (mcs) or enable .NET Framework 3.5 "
                       "(C:\\Windows\\Microsoft.NET\\Framework\\v3.5\\csc.exe), or pass --compiler.")

def is_roslyn(compiler):
    # Framework 3.5 csc cannot use Roslyn's deterministic and runtime flags.
    if Path(compiler).parent.name.lower() == "v3.5":
        return False
    try:
        result = subprocess.run([compiler, "/version"], capture_output=True, text=True, timeout=15)
    except (OSError, subprocess.SubprocessError):
        return False
    major = result.stdout.strip().split(".", 1)[0]
    return result.returncode == 0 and major.isdigit() and int(major) >= 2

def compile_mod(compiler, kind, work):
    output = work / (MOD_NAME + ".dll")
    flag_prefix = "-" if kind == "mcs" else "/"
    arguments = [compiler, flag_prefix + "noconfig", flag_prefix + "nostdlib+", flag_prefix + "target:library", flag_prefix + "platform:x86",
            flag_prefix + "optimize+", flag_prefix + "warn:4", flag_prefix + "debug-", flag_prefix + "out:" + str(output)]
    if kind == "mcs":
        arguments.append("-langversion:3")
    else:
        arguments.insert(1, "/nologo")
        if is_roslyn(compiler):
            arguments += ["/langversion:3", "/deterministic+", "/runtimemetadataversion:v2.0.50727"]
    arguments += [flag_prefix + "reference:" + str(work / reference) for reference in GAME_FILES]
    arguments += sorted(str(source) for source in (ROOT / "src").rglob("*.cs"))
    result = subprocess.run(arguments, capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError("compiling %s failed:\n%s" % (MOD_NAME, (result.stdout + result.stderr).strip()))
    data = make_build_repeatable(output.read_bytes())
    summary = assembly_details(data)
    if summary["machine"] != 0x14C or not summary["pe32"] or summary["runtime"] != "v2.0.50727":
        raise RuntimeError("%s is not a CLR v2 x86 assembly" % MOD_NAME)
    return data

def check_shared_names(declaration):
    if (declaration.tag != "ModConfiguration" or declaration.get("SchemaVersion") != "1"
            or not declaration.get("ID") or not declaration.get("Version")):
        raise ValueError("invalid MCM declaration")
    text = (ROOT / "src" / "mcmInterface.cs").read_text(encoding="utf-8")
    ui_ids = text[text.index("class UiIds"):]
    names = dict(re.findall(r'const string (\w+) = "([^"]+)";', text))
    for key, value in re.findall(r"const uint (\w+) = 0x([0-9A-Fa-f]+);", ui_ids):
        if IDS.get(key) != int(value, 16):
            raise ValueError(f"UiIds.{key} does not match the layout generator")
    for name, expected in (("RowWidth", ROW_WIDTH), ("RowHeight", ROW_HEIGHT)):
        found = re.search(r"const int %s = (\d+);" % name, ui_ids)
        if not found or int(found.group(1)) != expected:
            raise ValueError("UiIds.%s does not match the layout generator (%d)" % (name, expected))
    for key, value in LAYOUTS.items():
        if names.get(key) != value:
            raise ValueError("Layouts.%s does not match the layout generator" % key)
    core = (ROOT / "src" / "mcmCore.cs").read_text(encoding="utf-8")
    for name, expected in (("DeclarationType", XML), ("DeclarationGroup", MCM_DECLARATION_GROUP)):
        found = re.search(rf"const uint {name} = 0x([0-9A-Fa-f]+);", core)
        if not found or int(found.group(1), 16) != expected:
            raise ValueError(f"Registry.{name} does not match the build ({expected:#x})")
    if 'const string Prefix = "%s";' % UI_PREFIX not in core:
        raise ValueError("McmText.Prefix does not match the build (%s)" % UI_PREFIX)
    if 'const string ModId = "%s";' % declaration.get("ID") not in core:
        raise ValueError("McmSelf.ModId does not match the declaration ID")
    namespace, _, class_name = STARTUP_CLASS.rpartition(".")
    if "namespace " + namespace not in text or "public static class " + class_name not in text:
        raise ValueError("the bootstrap class %s is missing" % STARTUP_CLASS)
    version = re.search(r'AssemblyVersion\("([0-9.]+)"\)', text)
    if not version or not (version.group(1) + ".").startswith(declaration.get("Version") + "."):
        raise ValueError("AssemblyVersion does not match the declaration Version " + declaration.get("Version"))

KEYED_TEXT = (("NameKey", "Name"), ("DescriptionKey", "Description"), ("UnitsKey", "Units"), ("TextKey", "Text"))

def menu_text(root):
    table = {}
    for element in root.iter():
        for key_attr, text_attr in KEYED_TEXT:
            key, text = element.get(key_attr), element.get(text_attr)
            if key and text is not None:
                table[key] = text.strip()
    return table

def script_text(folder):
    table = {}
    pattern = re.compile(r'Ui\("([A-Za-z]+)",\s*"((?:[^"\\]|\\.)*)"')
    for path in sorted(Path(folder).rglob("*.cs")):
        for name, text in pattern.findall(path.read_text(encoding="utf-8")):
            text = ast.literal_eval('"' + text + '"')
            key = UI_PREFIX + name
            if key in table and table[key] != text:
                raise ValueError("UI string %s has two different English texts" % name)
            table[key] = text
    return table

def build_translations(folder, family, english):
    tables = {"en-US": dict(english)}
    for path in sorted(Path(folder).glob("*/strings.json")):
        tables.setdefault(path.parent.name, {}).update(json.loads(path.read_text(encoding="utf-8")))
    return [(stbl_key(locale, family), encode_stbl(table)) for locale, table in sorted(tables.items()) if table]

def build(arguments):
    output = Path(arguments.output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    print("Building Mod Configuration Menu...", flush=True)
    xml = (ROOT / "MCM" / "Configs" / "ModConfigurationMenu.mcm.xml").read_bytes()
    declaration = ET.fromstring(xml)
    check_shared_names(declaration)
    game_keys = set()
    game_folder = find_game_folder(arguments.game_dir)
    with tempfile.TemporaryDirectory() as work:
        work = Path(work)
        extract_game_files(game_folder, work, game_keys)
        compiler, kind = find_compiler(arguments.compiler)
        dll = compile_mod(compiler, kind, work)

    english = script_text(ROOT / "src")
    english.update(menu_text(declaration))
    resources = [
        ((S3SA, 0, fnv64(MOD_NAME)), wrap_s3sa(dll)),
        ((XML, 0, fnv64(STARTUP_CLASS)), INSTANTIATOR),
        ((XML, MCM_DECLARATION_GROUP, fnv64(declaration.get("ID"))), xml),
    ]
    resources += generate(game_folder / "UI" / "UI.package", game_keys)
    resources += build_translations(ROOT / "src" / "Localization", TEXT_TABLE, english)

    overrides = [describe_key(resource_key) for resource_key, _ in resources if resource_key in game_keys]
    if overrides:
        raise RuntimeError("MCM would override game resources: " + ", ".join(overrides))

    package = output / "MCM.package"
    write_package(package, resources)
    (output / (MOD_NAME + ".dll")).write_bytes(dll)
    verify_package(package, resources, dll)
    print("Build successful.")
    print("Output:", package.relative_to(ROOT) if package.is_relative_to(ROOT) else package)

# Reads the written package back: exactly the expected resources, and an S3SA that unwraps to the compiled assembly.
def verify_package(path, resources, dll):
    written = dict(read_resources(path))
    if written != dict(resources):
        raise RuntimeError("the written package does not hold exactly the built resources")
    counts = Counter(key[0] for key in written)
    if {kind: count for kind, count in counts.items() if kind != STBL} != {S3SA: 1, LAYO: len(LAYOUTS), XML: 2}:
        raise RuntimeError("unexpected package contents: %s" % counts)
    if unwrap_s3sa(written[(S3SA, 0, fnv64(MOD_NAME))])[:len(dll)] != dll:
        raise RuntimeError("the packaged assembly differs from " + MOD_NAME + ".dll")

def locate_game():
    locations = [os.environ.get("TS3_GAME_DIR")]
    steam = [Path(os.environ.get("ProgramFiles(x86)", "C:/Program Files (x86)")) / "Steam"]
    if os.name == "nt":
        import winreg
        for hive, path, name in [
                (winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Sims\The Sims 3", "Install Dir"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Sims(Steam)\The Sims 3", "Install Dir")]:
            try:
                with winreg.OpenKey(hive, path) as key:
                    value = winreg.QueryValueEx(key, name)[0]
                if name == "SteamPath":
                    steam.append(Path(value))
                else:
                    locations.append(value)
            except OSError:
                pass
    for library in list(steam):
        try:
            library_list = (library / "steamapps/libraryfolders.vdf").read_text(encoding="utf-8-sig")
            steam.extend(Path(folder_path.replace("\\\\", "\\")) for folder_path in re.findall(r'"path"\s+"([^"]+)"', library_list))
        except (OSError, UnicodeError):
            pass
    locations.extend(folder / "steamapps/common/The Sims 3" for folder in steam)
    for location in filter(None, locations):
        try:
            root = find_game_folder(location)
            if (root / "UI/UI.package").is_file():
                return root
        except ValueError:
            continue
    if not sys.stdin.isatty():
        raise ValueError("The Sims 3 was not found; pass --game-dir or set TS3_GAME_DIR.")
    return input("The Sims 3 folder or Game/Bin path: ").strip().strip('"')

def main():
    parser = argparse.ArgumentParser(description="Builds MCM.package from the source and the installed game.")
    parser.add_argument("--game-dir", help="The Sims 3 install folder.")
    parser.add_argument("--compiler", help="Path to csc.exe or mcs.")
    parser.add_argument("--output", default=str(ROOT / "build" / "output"))
    arguments = parser.parse_args()
    try:
        arguments.game_dir = arguments.game_dir or locate_game()
        if not arguments.game_dir:
            raise ValueError("A game installation folder is required.")
        build(arguments)
    except (EOFError, OSError, ValueError, RuntimeError, ET.ParseError, zlib.error, struct.error, subprocess.SubprocessError) as error:
        print("ERROR:", error, file=sys.stderr)
        return 1
    return 0

if __name__ == "__main__":
    sys.exit(main())
