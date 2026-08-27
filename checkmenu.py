import sqlite3, os
db = os.path.expandvars(r"%LOCALAPPDATA%\FastTransfer2\fasttransfer.db")
c = sqlite3.connect(db)
n = c.execute("SELECT COUNT(*) FROM context_menu WHERE [Group]='pane'").fetchone()[0]
print("pane count:", n)
for r in c.execute("SELECT Id,Label,Enabled,Sort,Kind FROM context_menu WHERE [Group]='pane' ORDER BY Sort"):
    print(r)
dev = c.execute("SELECT COUNT(*) FROM context_menu WHERE [Group]='device'").fetchone()[0]
print("device count:", dev)