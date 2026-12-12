import sys,re
l=[x for x in open(sys.argv[1],errors='replace') if '[CC]' in x and int(re.search(r'sent=(\d+)',x)[1])>50]
print('    ',l[-1][40:300].strip() if l else '-', '| engaged in',sum('hj=engaged' in x for x in l),'of',len(l))
