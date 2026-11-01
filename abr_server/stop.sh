nginx -s stop
pid=`ps aux | grep daphne.*application | grep -v grep | awk '{print $2}'`
if test X$pid != X ; then
	echo XXX
	kill -9 $pid
fi

