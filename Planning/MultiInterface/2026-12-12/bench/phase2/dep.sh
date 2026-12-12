#!/bin/bash
# dep.sh name host...   copies $S/srvN to the isolated test dir and restarts the test unit
S=/tmp/claude-1000/s/790579952006/scratchpad; n=$1; shift
tar czf $S/$n.tgz -C $S/$n $(ls $S/$n)
for h in "$@"; do scp -q $S/$n.tgz $h:/var/tmp/moztest/$n.tgz; ssh $h "cd /var/tmp/moztest; rm -rf $n; mkdir $n; tar xzf $n.tgz -C $n; SENV='$SENV' bash srv.sh $n"; done
