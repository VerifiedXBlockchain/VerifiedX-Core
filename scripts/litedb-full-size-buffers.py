"""
The buffer change at 0a86bff7b, before the log writer. See scripts/LiteDBWriter for the following change.

LiteDB keeps its read and write buffers in a pool, eight of each size class (16, 32, 64 ... 1,048,576 bytes). With none left
in a class it made one of just the length asked for, and kept that one too: the next longer text of the class got a buffer that
is too short, and was neither read nor written. The buffer it makes now has the full size of its class. In LiteDB.ArrayPool<T>:

    public T[] Rent(int minSize)
    {
        ...
        T[] array = _buckets[bucketIndex].TryPop();
        if (array != null) return array;
        return new T[minSize];                  // before
        return new T[16 << bucketIndex];        // now
    }

Only the instructions of that method change, in place: no other byte of the file does, and nothing in it moves.

To check the file, or to make it again:

    git show 0a86bff7b^:Assemblies/LiteDB.dll > before.dll
    git show 0a86bff7b:Assemblies/LiteDB.dll > buffers.dll
    python scripts/litedb-full-size-buffers.py before.dll after.dll
    cmp after.dll buffers.dll
"""
import hashlib
import sys

BEFORE_SHA256 = "bfa7512d886adeb3f25c3645d36b088f692870e7a483f0e80661d6d5a8dfb9b3"

# ArrayPool<T>.Rent from its test of the bucket index on ("??": a metadata token, kept as it is).
BEFORE = """
    06  16  2F 07                bucketIndex >= 0 ?
    03  8D t1 t1 t1 t1  2A       no:  return new T[minSize]
    02  7B t2 t2 t2 t2  06  9A   yes: _buckets[bucketIndex]
    6F t3 t3 t3 t3               .TryPop()
    0B  07  2C 02                array = it; is it null?
    07  2A                       no:  return array
    03  8D t1 t1 t1 t1  2A       yes: return new T[minSize]
"""
AFTER = """
    06  16  2F 03                bucketIndex >= 0 ?
    03  2B 15                    no:  minSize, on to "new T[]"
    02  7B t2 t2 t2 t2  06  9A   yes: _buckets[bucketIndex]
    6F t3 t3 t3 t3               .TryPop()
    25  2D 0D                    is it null? no: on to "return"
    26  1F 10  06  62            yes: 16 << bucketIndex
    8D t1 t1 t1 t1               new T[]
    00  00  00                   (nothing: the method keeps its length, and ends with its "return")
    2A                           return
"""


def codes(listing):
    found = []
    for line in listing.strip().splitlines():
        for word in line.split():
            if len(word) != 2 or not (word[0] == "t" or all(c in "0123456789ABCDEF" for c in word)):
                break
            found.append(word)
    return found


def main(source, target):
    data = bytearray(open(source, "rb").read())
    if hashlib.sha256(data).hexdigest() != BEFORE_SHA256:
        sys.exit("Not the LiteDB.dll this was written for.")
    before, after = codes(BEFORE), codes(AFTER)
    assert len(before) == len(after)

    def tokens_at(at):
        """The tokens there, if the instructions at this place are those of BEFORE."""
        tokens, seen = {}, {}
        for i, word in enumerate(before):
            if word[0] != "t":
                if data[at + i] != int(word, 16):
                    return None
                continue
            place = seen.get(word, 0)
            seen[word] = place + 1
            if tokens.setdefault((word, place % 4), data[at + i]) != data[at + i]:
                return None
        return tokens

    places = [(at, t) for at in range(len(data) - len(before)) if (t := tokens_at(at)) is not None]
    if len(places) != 1:
        sys.exit(f"The method was found {len(places)} times.")
    at, tokens = places[0]
    seen = {}
    for i, word in enumerate(after):
        if word[0] == "t":
            place = seen.get(word, 0)
            seen[word] = place + 1
            value = tokens[(word, place % 4)]
        else:
            value = int(word, 16)
        data[at + i] = value
    open(target, "wb").write(data)
    print(f"{len(before)} bytes from {at:#x} on; sha256 {hashlib.sha256(data).hexdigest()}")


if __name__ == "__main__":
    main(*sys.argv[1:3])
