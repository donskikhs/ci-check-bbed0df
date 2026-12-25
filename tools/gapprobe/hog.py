import multiprocessing as m, time, sys
def f(t):
    e=time.time()+t
    while time.time()<e: pass
if __name__=="__main__":
    ps=[m.Process(target=f,args=(float(sys.argv[2]),)) for _ in range(int(sys.argv[1]))]
    [p.start() for p in ps]; [p.join() for p in ps]
