import sqlite3, sys
c = sqlite3.connect("file:" + sys.argv[1] + "?mode=ro", uri=True)
with open(sys.argv[2], "w") as f:
    for (i, b) in c.execute("select id, branch_id from package_ops order by seq"):
        f.write(i + "\t" + b + "\n")
