from pathlib import Path
import ctypes as c,time,struct
dll=c.CDLL(str((Path(__file__).parent/'bin/AlyntVideo.dll').resolve()))
def verify(w,h,count):
 e=c.c_void_p()
 d=c.c_void_p()
 for mode,obj in [(1,e),(0,d)]:
  r=dll.Create(mode,w,h,c.byref(obj))
  print('create',mode,w,h,hex(r&0xffffffff))
  assert r==0
 # Red/green across the top and blue/white across the bottom.
 colors=[bytes(v) for v in [(0,0,240,255),(0,240,0,255),(240,0,0,255),(240,240,240,255)]]
 raw=c.create_string_buffer(b''.join(((colors[i]*(w//2)+colors[i+1]*(w//2))*(h//2)) for i in [0,2]))
 out=c.create_string_buffer(w*h*4)
 rgb=c.create_string_buffer(w*h*4)
 start=time.perf_counter()
 frames=0
 for i in range(count):
  if i==8: dll.RequestKey(e)
  key=c.c_int()
  n=dll.ProcessFrame(e,raw,len(raw),w*4,out,len(out),c.byref(key))
  if n<0: raise ValueError(hex(n&0xffffffff))
  if not n:continue
  if i==8: assert key.value
  if key.value or i<3:print('enc',i,n,key.value,out[:20].hex())
  m=dll.ProcessFrame(d,out,n,0,None,0,c.byref(key))
  if m<0:raise ValueError(hex(m&0xffffffff))
  if not m:continue
  frames+=1
  dll.Render(d,rgb,640,360,0)
  if frames==1:
   for rot,order in enumerate([(0,1,2,3),(2,0,3,1),(3,2,1,0),(1,3,0,2)]):
    for fit in (0,32):
     for unity in (0,1):
      dll.Render(d,rgb,640,360,((rot|4|fit)<<1)|unity)
      for (x,y),index in zip([(271,95),(369,95),(271,265),(369,265)],order):
       startPixel=((359-y if unity else y)*640+x)*4
       pixel=rgb[startPixel:startPixel+3]
       if unity:pixel=pixel[::-1]
       assert all(abs(a-b)<28 for a,b in zip(pixel,colors[index])), (rot,fit,unity,index,pixel)
      if fit and rot%2:assert rgb[:4]==bytes((0,0,0,255))
   print("Verified orientation, crop, fit and Unity channel order")
   dll.Render(d,rgb,640,360,0)
  assert rgb[2][0]>210 and rgb[0][0]<30
 print('decoded',frames,'/',count,'time ms/frame',round(1000*(time.perf_counter()-start)/count,2))
 dll.Destroy(e);dll.Destroy(d)
 assert frames>=count-2
verify(1280,720,75)
verify(1920,1080,12)