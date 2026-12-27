"""Makes fb25-arrays.fdb: no SQL can write an array, so this goes through the API of Firebird 2.5.

python tests/fixtures/sql/arrays.py third_party/engines/2.5 tests/fixtures/fb25-arrays.fdb
"""
import ctypes, os, random, struct, subprocess, sys

engine, path = (os.path.abspath(argument) for argument in sys.argv[1:])
random = random.Random(5)
whole = lambda size: lambda: random.choice([bytes(size), b"\xff" * (size - 1) + b"\x7f", random.randbytes(size)])
day, moment = lambda: struct.pack("<i", random.randint(-600000, 2900000)), lambda: struct.pack("<I", random.randint(0, 863999999))
words = lambda *texts: lambda: random.choice(texts)
TYPES = [
    ("smallint", whole(2)), ("integer", whole(4)), ("bigint", whole(8)), ("numeric(9, 2)", whole(4)), ("numeric(18, 4)", whole(8)),
    ("float", lambda: struct.pack("<f", random.uniform(-1e30, 1e30))), ("double precision", lambda: struct.pack("<d", random.uniform(-1e300, 1e300))),
    ("date", day), ("time", moment), ("timestamp", lambda: day() + moment()),
    ("char(5) character set utf8", words("añ€b".encode(), b"", b"xyz   ")), ("varchar(20) character set utf8", words("ñandú €".encode(), b"", b" lead", b"trail  ")),
    # What a program wrote that did not say which character set it uses, and texts longer than their column.
    ("varchar(20) character set utf8", words(b"a\xf1o", b"\xe9", b"plain")), ("char(5) character set ascii", words(b"a\xf1")), ("varchar(5) character set ascii", words(b"a\xf1", b"a")),
    ("varchar(5) character set unicode_fss", words(b"a\xf1o", b"eleven lett")), ("char(5) character set win1252", words(b"a\xf1o")),
]


bounds = lambda kind, limits: kind.replace(" character set", f"{limits} character set") if " character set" in kind else kind + limits
sql = "".join(f"create table a{i} (id integer not null primary key, v {bounds(kind, ' [3]')}, w {bounds(kind, ' [-2:1, 0:2]')});\n" for i, (kind, _) in enumerate(TYPES))
environment = {**os.environ, "FIREBIRD": engine, "ISC_USER": "SYSDBA"}
subprocess.run([os.path.join(engine, "isql.exe"), "-q", "-bail"], input=f"create database '{path}' page_size 4096;\n{sql}commit;\n", text=True, check=True, stdout=subprocess.DEVNULL, env=environment, cwd=engine)

os.environ.update(FIREBIRD=engine, ISC_USER="SYSDBA")
os.add_dll_directory(engine)
os.chdir(engine)
fb = ctypes.CDLL(os.path.join(engine, "fbembed.dll"))
status, database, transaction = (ctypes.c_ssize_t * 20)(), ctypes.c_uint(0), ctypes.c_uint(0)


def check(code):
    if code: raise SystemExit(f"Firebird error {status[1]}")


class Variable(ctypes.Structure):
    _fields_ = [(name, ctypes.c_short) for name in ("type", "scale", "subtype", "length")] + [("data", ctypes.c_void_p), ("null", ctypes.c_void_p)] \
        + [(f"{kind}{i}", what) for i in range(4) for kind, what in (("size", ctypes.c_short), ("name", ctypes.c_char * 32))]


class Description(ctypes.Structure):
    _fields_ = [("version", ctypes.c_short), ("id", ctypes.c_char * 8), ("bytes", ctypes.c_int), ("room", ctypes.c_short), ("count", ctypes.c_short), ("variables", Variable * 2)]


class Block(ctypes.Structure):
    _fields_ = [("database", ctypes.c_void_p), ("length", ctypes.c_long), ("options", ctypes.c_void_p)]


options = b"\x01\x1c\x06SYSDBA\x30\x04NONE"
check(fb.isc_attach_database(status, len(path), path.encode(), ctypes.byref(database), len(options), options))
check(fb.isc_start_multiple(status, ctypes.byref(transaction), 1, ctypes.byref(Block(ctypes.addressof(database), 0, None))))
for i, (kind, value) in enumerate(TYPES):
    for row in range(4):
        identifiers, nulls, description = (ctypes.c_longlong * 2)(), (ctypes.c_short * 2)(), Description(version=1, room=2, count=2)
        for k, column in enumerate((b"V", b"W")):
            bounds_of = ctypes.create_string_buffer(136)
            check(fb.isc_array_lookup_bounds(status, ctypes.byref(database), ctypes.byref(transaction), b"A%d" % i, column, bounds_of))
            length, count = struct.unpack_from("<H", bounds_of.raw, 2)[0], 3 if k == 0 else 12
            if kind.startswith("varchar"): item = lambda: (lambda text: struct.pack("<H", len(text)) + text.ljust(length, b"\0"))(value())
            elif kind.startswith("char"): item = lambda: value()[:length].ljust(length)
            else: item = value
            data = b"".join(item() for _ in range(count))
            size = ctypes.c_int(len(data))
            nulls[k] = -1 if (row, k) == (3, 0) else 0
            if nulls[k] == 0: check(fb.isc_array_put_slice(status, ctypes.byref(database), ctypes.byref(transaction), ctypes.byref(identifiers, 8 * k), bounds_of, ctypes.create_string_buffer(data, len(data)), ctypes.byref(size)))
            variable = description.variables[k]
            variable.type, variable.length = 541, 8
            variable.data, variable.null = ctypes.addressof(identifiers) + 8 * k, ctypes.addressof(nulls) + 2 * k
        check(fb.isc_dsql_exec_immed2(status, ctypes.byref(database), ctypes.byref(transaction), 0, f"insert into a{i} (id, v, w) values ({row}, ?, ?)".encode(), 3, ctypes.byref(description), None))
check(fb.isc_commit_transaction(status, ctypes.byref(transaction)))
check(fb.isc_detach_database(status, ctypes.byref(database)))
