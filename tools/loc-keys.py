"""Lists every English UI text of the app (the keys of Compress/Lang/*.json).

    python tools/loc-keys.py            -> writes tools/loc-keys.txt (one JSON string per line)
    python tools/loc-keys.py --check    -> prints the keys each language file is missing or no longer uses

Sources: static texts in the XAML files (translated at start by L.Apply), every L.T / L.F / L.Plural /
L.TranslateTo literal in the C# code, and a few lists of names that are translated where they are shown.
"""
import glob, json, os, re, sys
import xml.etree.ElementTree as ET

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'Compress')
XAML_ATTRS = {'Text', 'Content', 'ToolTip', 'Title', 'Header', 'ButtonText', 'NewFileHint', 'ReplaceHint'}
LIT = r'"((?:\\.|[^"\\])*)"'
# Lists of names in the code that are passed through L.T where they are displayed.
NAME_LISTS = [
    (r'Core/VideoEngine.Convert.cs', r'new\(ConvertFormat\.\w+, "[^"]*", "[^"]*", ' + LIT),
    (r'Pages/ShortsPage.xaml.cs', r'DefaultNames = \[(.*)\]'),
    (r'Core/AppUi.cs', r'Z\(' + LIT),
    (r'Core/Subtitles.cs', r'new\("auto", ' + LIT),
    (r'Pages/ShortsPage.xaml.cs', r'BlankGame = ' + LIT),
    (r'Controls/SaveModeSelector.cs', r'Segment\((' + LIT + r', group, ' + LIT + r')\)'),
    (r'Controls/SaveModeSelector.cs', r'Hint(?: \{ get; set; \})? = ' + LIT),
]


# Page names shown as titles (MainWindow passes them through L.T).
EXTRA_KEYS = ['Converter', 'Merge']


def is_text(s):
    return bool(re.search(r'[A-Za-z]{2,}', s)) and not re.fullmatch(r'[A-Z]?[a-z]+[A-Z]\w*', s)


def unescape_cs(s):
    return re.sub(r'\\(.)', lambda m: {'n': '\n', 't': '\t', '"': '"', '\\': '\\'}.get(m.group(1), m.group(0)), s)


def keys():
    found = []
    for path in glob.glob(os.path.join(ROOT, '**', '*.xaml'), recursive=True):
        if os.sep + 'obj' + os.sep in path or os.sep + 'bin' + os.sep in path or 'Theme.xaml' in path:
            continue
        for el in ET.parse(path).iter():
            for name, value in el.attrib.items():
                if name.split('}')[-1] in XAML_ATTRS and is_text(value) and '{' not in value[:1]:
                    found.append(value)
            if el.text and el.text.strip() and is_text(el.text.strip()) and el.tag.split('}')[-1] in ('TextBlock', 'Run'):
                found.append(el.text.strip())
    for path in glob.glob(os.path.join(ROOT, '**', '*.cs'), recursive=True):
        if os.sep + 'obj' + os.sep in path or os.sep + 'bin' + os.sep in path:
            continue
        code = open(path, encoding='utf-8').read()
        for m in re.finditer(r'L\.(T|F)\(\s*' + LIT, code):
            found.append(unescape_cs(m.group(2)))
        for m in re.finditer(r'L\.Plural\([^,]+,\s*' + LIT + r'\s*,\s*' + LIT, code):
            found += [unescape_cs(m.group(1)), unescape_cs(m.group(2))]
        for m in re.finditer(r'L\.TranslateTo\([^,]+,\s*' + LIT, code):
            found.append(unescape_cs(m.group(1)))
    for rel, pattern in NAME_LISTS:
        code = open(os.path.join(ROOT, rel), encoding='utf-8').read()
        for m in re.finditer(pattern, code):
            inner = m.group(1)
            found += [unescape_cs(x) for x in re.findall(LIT, inner)] if '"' in inner else [unescape_cs(inner)]
    found += EXTRA_KEYS
    seen, ordered = set(), []
    for k in found:
        if k not in seen and is_text(k):
            seen.add(k)
            ordered.append(k)
    return ordered


if __name__ == '__main__':
    all_keys = keys()
    if '--check' in sys.argv:
        for path in sorted(glob.glob(os.path.join(ROOT, 'Lang', '*.json'))):
            table = json.load(open(path, encoding='utf-8'))
            missing = [k for k in all_keys if not table.get(k)]
            unused = [k for k in table if k not in all_keys]
            print(f'{os.path.basename(path)}: {len(table)} entries, {len(missing)} missing, {len(unused)} unused')
            for k in missing[:20]:
                print('   missing:', json.dumps(k, ensure_ascii=False))
            for k in unused[:20]:
                print('   unused: ', json.dumps(k, ensure_ascii=False))
    else:
        out = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'loc-keys.txt')
        with open(out, 'w', encoding='utf-8') as f:
            for k in all_keys:
                f.write(json.dumps(k, ensure_ascii=False) + '\n')
        print(len(all_keys), 'keys ->', out)
