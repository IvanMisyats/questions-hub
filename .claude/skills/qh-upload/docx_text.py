"""Print the paragraphs of a DOCX as plain text (standard library only), to compare a package with its import.

Usage: python -I -X utf8 docx_text.py <file.docx> [--numbers]
  --numbers  prefix each paragraph with its index (handy to point at a place in the source)

Tables are printed row by row with cells separated by " | ". Images are shown as [image].
"""
import sys
import zipfile
import xml.etree.ElementTree as ET

W = '{http://schemas.openxmlformats.org/wordprocessingml/2006/main}'


def paragraph_text(p):
    parts = []
    for node in p.iter():
        if node.tag == W + 't':
            parts.append(node.text or '')
        elif node.tag == W + 'tab':
            parts.append('\t')
        elif node.tag in (W + 'br', W + 'cr'):
            parts.append('\n')
        elif node.tag.endswith('}drawing') or node.tag.endswith('}pict'):
            parts.append('[image]')
    return ''.join(parts)


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    numbers = '--numbers' in sys.argv
    with zipfile.ZipFile(sys.argv[1]) as z:
        body = ET.fromstring(z.read('word/document.xml')).find(W + 'body')
    index = 0
    for element in body:
        if element.tag == W + 'p':
            lines = [paragraph_text(element)]
        elif element.tag == W + 'tbl':
            lines = [' | '.join(paragraph_text(cell) for cell in row.iter(W + 'tc')) for row in element.iter(W + 'tr')]
        else:
            continue
        for line in lines:
            print(f'{index:4d}  {line}' if numbers else line)
            index += 1


if __name__ == '__main__':
    main()
