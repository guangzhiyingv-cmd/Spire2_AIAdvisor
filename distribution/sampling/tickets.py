"""Every launch spends one immutable ticket before sending RESET to the host."""
import hashlib
import os
from pathlib import Path

ROLES = ('IRONCLAD','SILENT','DEFECT','FOOL','REGENT','NECROBINDER')
LIMIT = 1000
ALPHABET = '0123456789ABCDEFGHJKLMNPQRSTUVWXYZ'
GAME = 'ddceb87905b6096deb7be975922e24a53992453675df26df545b1c46b1826c5d'

def seed(role, i):
    if role not in ROLES or type(i) is not int or not 0 <= i < LIMIT:
        raise ValueError((role,i))
    raw = hashlib.sha256(f'spire22/standard/A10/20261204/{role}/{i}'.encode()).digest()
    n = int.from_bytes(raw[:8], 'big') % (34**12)
    return ''.join(ALPHABET[(n//34**k)%34] for k in reversed(range(12))), n

def reserve(root, role, i):
    name, n = seed(role,i)
    path = Path(root)/role/f'{i:04}.started'
    path.parent.mkdir(parents=True,exist_ok=True)
    try:
        with path.open('x',encoding='ascii') as f:
            f.write(name)
            f.flush()
            os.fsync(f.fileno())
    except FileExistsError:
        return None
    if os.name == 'posix':
        fd = os.open(path.parent, os.O_RDONLY)
        try: os.fsync(fd)
        finally: os.close(fd)
    return name,n
