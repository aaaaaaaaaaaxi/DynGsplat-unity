python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/4K_Actor3_Violin/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/4K_Actor3_Violin/ckt_compressed_200 \
  --st 0 \
  --ed 199 \
  --codebook_size 16385 \
  --len_block 20 \
  --data_name 4K_Actor3_Violin

python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/4K_Actor3_Violin/track/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/4K_Actor3_Violin/joint_ckt_compressed_40 \
  --st 0 \
  --ed 39 \
  --codebook_size 16385 \
  --len_block 20 \
  --data_name 4K_Actor3_Violin


python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue_3/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue_4/ckt_compressed_250 \
  --st 0 \
  --ed 249 \
  --codebook_size 16385 \
  --len_block 20 \
  --data_name caiyunzhuiyue_2


python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/ckt_compressed_250 \
  --st 0 \
  --ed 249 \
  --codebook_size 16385 \
  --len_block 20 \
  --data_name caiyunzhuiyue

# 尝试切换block大小



# 压缩joint版本，joint比较小
nohup python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/joint_ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/joint_ckt_compressed_400_900 \
  --st 400 \
  --ed 899 \
  --codebook_size 16385 \
  --len_block 20 \
  --data_name caiyunzhuiyue \
  > /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/compress_joint.log 2>&1 < /dev/null &


# 修改compress后
nohup python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/ckt_compressed_2993 \
  --st 0 \
  --ed 2992 \
  --codebook_size 16385 \
  --len_block 10 \
  --data_name caiyunzhuiyue \
  > /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/ckt_compressed_2993.log 2>&1 < /dev/null &


# 压缩低质量ply
nohup python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/ckt_low \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/low_quality_ckt_compressed_2993 \
  --st 0 \
  --ed 2992 \
  --codebook_size 16385 \
  --len_block 10 \
  --data_name caiyunzhuiyue \
  > /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/caiyunzhuiyue/low_quality_ckt_compressed_2993.log 2>&1 < /dev/null &


nohup CUDA_VISIBLE_DEVICES=7 python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/guzheng/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/guzheng/ckt_compressed_1000 \
  --st 0 \
  --ed 999 \
  --codebook_size 16385 \
  --len_block 10 \
  --data_name guzheng \
  > /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/guzheng/ckt_compressed_1000.log 2>&1 < /dev/null &

CUDA_VISIBLE_DEVICES=7 nohup python compress.py \
  --data_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/huangmeixi/ckt \
  --output_path /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/huangmeixi/ckt_compressed_110_end \
  --st 110 \
  --ed 2218 \
  --codebook_size 16385 \
  --len_block 10 \
  --data_name huangmeixi \
  > /hpc2hdd/home/ntang745/workspace/DualGS/trained_models/huangmeixi/ckt_compressed_110_end.log 2>&1 < /dev/null &

