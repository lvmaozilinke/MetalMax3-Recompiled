def unpack(d):
 assert d[16]==17
 n=int.from_bytes(d[17:20],'little')
 out=bytearray();it=iter(d[20:])
 while len(out)<n:
  flags=next(it)
  for bit in range(7,-1,-1):
   if len(out)>=n:break
   b=next(it)
   if not flags>>bit&1:out.append(b);continue
   h=b>>4
   if h<2:
    v=(b&15)*256+next(it)
    if h:v=v*256+next(it)
    size=(v>>4)+(273 if h else 17)
    b=v
   else:size=h+1
   back=(b&15)*256+next(it)+1
   for _ in range(size):out.append(out[-back])
 return out
