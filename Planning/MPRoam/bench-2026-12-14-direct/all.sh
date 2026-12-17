cd "$(dirname "$0")"; for c in direct roam udp tcp tcprst all5 all20; do bash rec1.sh $c; done
# Wants server/ and cli/ (published MozASPServer and MozVPN_CLI), home/ and logs/ beside it. SFX=name keeps runs apart.
